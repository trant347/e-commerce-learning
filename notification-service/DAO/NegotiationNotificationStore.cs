using MongoDB.Driver;
using notification_service.Model;

namespace notification_service.DAO;

public interface INegotiationNotificationStore
{
    Task<bool> TryInsertAsync(NotificationEventModel notification, CancellationToken cancellationToken);
}

public sealed class NegotiationNotificationStore(IMongoClient client) : INegotiationNotificationStore
{
    private readonly IMongoCollection<NotificationEventModel> _notifications = client.GetDatabase("NotificationDB")
        .GetCollection<NotificationEventModel>("Notifications")
        .WithReadPreference(ReadPreference.Primary)
        .WithReadConcern(ReadConcern.Majority)
        .WithWriteConcern(WriteConcern.WMajority.With(journal: true));

    public async Task<bool> TryInsertAsync(NotificationEventModel notification, CancellationToken cancellationToken)
    {
        try
        {
            await _notifications.InsertOneAsync(notification, cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            // A local uniqueness conflict alone doesn't prove the original insert is durable.
            if (await _notifications.Find(n => n.Id == notification.Id && n.RecipientEmail == notification.RecipientEmail)
                .AnyAsync(cancellationToken))
                return false;
            throw;
        }
    }
}
