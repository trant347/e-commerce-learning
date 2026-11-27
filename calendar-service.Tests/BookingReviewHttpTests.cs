using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using calendar_service.Auth;
using calendar_service.Controllers;
using calendar_service.Services.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace calendar_service.Tests
{
    public class BookingReviewHttpTests
    {
        [Fact]
        public async Task BothRoutes_RequireAnAuthenticatedUsernameBeforeBinding()
        {
            var service = new Mock<IBookingReviewService>(MockBehavior.Strict);
            await using var api = await ReviewApi.StartAsync(service.Object);
            foreach (var token in new[] { null, "invalid", api.Token(null), api.Token(" \t") })
            {
                using var write = await api.SendAsync(HttpMethod.Post, "/api/booking/bad-id/review", token, "{");
                using var read = await api.SendAsync(HttpMethod.Get, "/api/taskmasters/bad-id/reviews?page=bad", token);
                Assert.Equal(HttpStatusCode.Unauthorized, write.StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
            }
            service.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task InvalidBodySyntaxAndPaging_AreRejectedBeforeServiceCall()
        {
            var service = new Mock<IBookingReviewService>(MockBehavior.Strict);
            await using var api = await ReviewApi.StartAsync(service.Object);
            var token = api.Token("alice");
            foreach (var body in new[] { "{", "[]", "42" })
            {
                using var write = await api.SendAsync(HttpMethod.Post,
                    "/api/booking/507f1f77bcf86cd799439011/review", token, body);
                await ReviewApi.AssertFieldErrorAsync(write, "$");
            }

            const string profile = "/api/taskmasters/507f1f77bcf86cd799439012/reviews";
            foreach (var (url, field) in new[]
            {
                ("/api/taskmasters/bad-id/reviews", "taskMasterId"),
                (profile + "?page=0", "page"),
                (profile + "?page=1001", "page"),
                (profile + "?page=1.5", "page"),
                (profile + "?pageSize=0", "pageSize"),
                (profile + "?pageSize=51", "pageSize"),
                (profile + "?pageSize=bad", "pageSize")
            })
            {
                using var read = await api.SendAsync(HttpMethod.Get, url, token);
                await ReviewApi.AssertFieldErrorAsync(read, field);
            }
            service.VerifyNoOtherCalls();
        }
    }

    internal sealed class ReviewApi(WebApplication app, HttpClient client, byte[] signingKey) : IAsyncDisposable
    {
        public static async Task<ReviewApi> StartAsync(IBookingReviewService service)
        {
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddControllers().AddApplicationPart(typeof(BookingReviewController).Assembly);
            builder.Services.Configure<JwtSettings>(options => options.Secret = secret);
            builder.Services.AddSingleton(service);
            var app = builder.Build();
            app.UseMiddleware<JwtAuthMiddleware>();
            app.MapControllers();
            await app.StartAsync();
            return new ReviewApi(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) },
                Encoding.UTF8.GetBytes(secret));
        }

        public string Token(string? username, params string[] roles)
        {
            var header = Encode(Encoding.UTF8.GetBytes("""{"alg":"HS256"}"""));
            var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new
            {
                sub = username,
                authorities = roles,
                exp = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()
            }));
            var input = $"{header}.{payload}";
            return $"{input}.{Encode(HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(input)))}";
        }

        public async Task<HttpResponseMessage> SendAsync(
            HttpMethod method, string path, string? token, string? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return await client.SendAsync(request);
        }

        public static async Task AssertFieldErrorAsync(HttpResponseMessage response, string field)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(json.RootElement.GetProperty("errors").TryGetProperty(field, out var messages),
                json.RootElement.GetRawText());
            Assert.NotEmpty(messages.EnumerateArray());
        }

        private static string Encode(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
