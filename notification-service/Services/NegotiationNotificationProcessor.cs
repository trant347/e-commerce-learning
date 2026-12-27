using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using notification_service.Contracts;
using notification_service.DAO;
using notification_service.Model;

namespace notification_service.Services;

public sealed class NegotiationNotificationProcessor(
    INegotiationNotificationStore store, INotificationService notifications)
{
    public async Task ProcessAsync(NegotiationEventV1 message, CancellationToken cancellationToken)
    {
        var (text, notifyRequester, notifyTaskMaster) = message.EventType switch
        {
            NegotiationEventV1.Offered => ("You received a negotiation offer.", false, true),
            NegotiationEventV1.Countered => ("Your negotiation received a counteroffer.", true, false),
            NegotiationEventV1.Agreed => ("Your negotiation reached an agreement.", true, true),
            NegotiationEventV1.Declined => ("Your negotiation was declined.", true, false),
            NegotiationEventV1.Expired => ("Your negotiation expired.", true, true),
            NegotiationEventV1.Cancelled => ("Your negotiation was cancelled.", true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(message), "Unsupported negotiation event type.")
        };
        var recipients = new HashSet<string>(StringComparer.Ordinal);
        if (notifyRequester)
            recipients.Add(NotificationConsumerWorker.NormalizeRecipient(message.RequesterUsername));
        if (notifyTaskMaster && message.Payload.WasSent != false)
            recipients.Add(NotificationConsumerWorker.NormalizeRecipient(message.TaskMasterUsername));

        foreach (var recipient in recipients)
        {
            var notification = new NotificationEventModel
            {
                Id = $"negotiation-{message.EventId:D}-{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(recipient))}",
                RecipientEmail = recipient,
                Timestamp = message.OccurredAt,
                Type = message.EventType,
                Message = text
            };
            if (await store.TryInsertAsync(notification, cancellationToken))
                await notifications.SendNotificationAsync(notification);
        }
    }
}
