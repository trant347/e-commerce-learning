using calendar_service.Model;
using MongoDB.Bson;
using MongoDB.Driver;

namespace calendar_service.Services.DAO;

public sealed partial class NegotiationRepository
{
    private const string DispatchIndexName = "negotiation_dispatch_due";
    private const string NextDispatch = nameof(Negotiation.NextDispatchAtUtc);
    private const string LeaseToken = nameof(Negotiation.DispatchLeaseToken);
    private const string Attempts = nameof(Negotiation.DispatchAttemptCount);
    private const string Events = nameof(Negotiation.PendingEvents);
    private const string Delivered = nameof(NegotiationOutboxEntry.DispatchedAtUtc);
    private const string EventIdPath = "Envelope.EventId";
    private const string Now = "$$NOW";
    private const string Remove = "$$REMOVE";

    public sealed record DispatchClaim(string NegotiationId, string Token, NegotiationOutboxEntry Entry, int Attempt);

    private static CreateIndexModel<Negotiation> DispatchIndex() => new(
        Builders<Negotiation>.IndexKeys.Ascending(n => n.NextDispatchAtUtc).Ascending(n => n.Id),
        new CreateIndexOptions<Negotiation>
        {
            Name = DispatchIndexName,
            PartialFilterExpression = Builders<Negotiation>.Filter.Exists(NextDispatch)
        });

    public Task<UpdateResult> RecoverUnscheduledEventsAsync(CancellationToken cancellationToken) =>
        _durableCollection.UpdateManyAsync(
            Builders<Negotiation>.Filter.Exists(NextDispatch, false)
                & Builders<Negotiation>.Filter.ElemMatch(n => n.PendingEvents, e => e.DispatchedAtUtc == null),
            SetFields(new BsonDocument(NextDispatch, Now)), cancellationToken: cancellationToken);

    public Task<List<string>> FindDueForDispatchAsync(DateTime cutoffUtc, int limit, CancellationToken cancellationToken) =>
        _durableCollection.Find(Builders<Negotiation>.Filter.Exists(NextDispatch)
                & Builders<Negotiation>.Filter.Lte(n => n.NextDispatchAtUtc, cutoffUtc),
                new FindOptions { Hint = DispatchIndexName })
            .SortBy(n => n.NextDispatchAtUtc).ThenBy(n => n.Id)
            .Project(n => n.Id)
            .Limit(limit)
            .ToListAsync(cancellationToken);

    public async Task<DispatchClaim?> TryClaimDispatchAsync(
        string id, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        var match = ById(id) & new BsonDocument("$expr", new BsonDocument("$lte",
            new BsonArray { "$" + NextDispatch, Now }));
        // A missing schedule is never claimable, even if a different worker just drained the outbox.
        match &= Builders<Negotiation>.Filter.Exists(NextDispatch);
        var token = Guid.NewGuid().ToString("N");
        var claimed = await _durableCollection.FindOneAndUpdateAsync(match, SetFields(new BsonDocument
        {
            { LeaseToken, token },
            { NextDispatch, TimeFromNow(leaseDuration) },
            { Attempts, new BsonDocument("$add", new BsonArray { IfNull("$" + Attempts, 0), 1 }) }
        }), new FindOneAndUpdateOptions<Negotiation> { ReturnDocument = ReturnDocument.After }, cancellationToken);
        if (claimed is null)
            return null;

        var oldest = claimed.PendingEvents?.FirstOrDefault(e => e.DispatchedAtUtc is null)
            ?? throw new InvalidOperationException($"Scheduled negotiation {id} has no pending event.");
        return new DispatchClaim(id, token, oldest, claimed.DispatchAttemptCount);
    }

    public Task<bool> RenewDispatchAsync(DispatchClaim claim, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
        UpdateDispatchAsync(CurrentLease(claim), SetFields(new BsonDocument(NextDispatch, TimeFromNow(leaseDuration))),
            cancellationToken);

    public Task<bool> RetryDispatchAsync(DispatchClaim claim, TimeSpan delay, CancellationToken cancellationToken) =>
        UpdateDispatchAsync(CurrentEvent(claim), SetFields(new BsonDocument
        {
            { NextDispatch, TimeFromNow(delay) },
            { LeaseToken, Remove }
        }), cancellationToken);

    public Task<bool> MarkDispatchedAsync(DispatchClaim claim, CancellationToken cancellationToken) =>
        UpdateDispatchAsync(CurrentEvent(claim), SetFields(new BsonDocument
        {
            { Events, new BsonDocument("$map", new BsonDocument
                {
                    { "input", "$" + Events },
                    { "as", "entry" },
                    { "in", new BsonDocument("$cond", new BsonArray
                        {
                            SameEvent("$$entry", claim),
                            new BsonDocument("$mergeObjects", new BsonArray { "$$entry", new BsonDocument(Delivered, Now) }),
                            "$$entry"
                        })
                    }
                })
            },
            { LeaseToken, Remove },
            { Attempts, Remove }
        }, new BsonDocument(NextDispatch, new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$gt", new BsonArray { new BsonDocument("$size", PendingEvents()), 0 }),
            Now,
            Remove
        }))), cancellationToken);

    private async Task<bool> UpdateDispatchAsync(
        FilterDefinition<Negotiation> match, UpdateDefinition<Negotiation> update, CancellationToken cancellationToken)
    {
        var result = await _durableCollection.UpdateOneAsync(match, update, cancellationToken: cancellationToken);
        return result.MatchedCount == 1;
    }

    private static FilterDefinition<Negotiation> ById(string id) =>
        Builders<Negotiation>.Filter.Eq(n => n.Id, id);

    private static FilterDefinition<Negotiation> CurrentLease(DispatchClaim claim) =>
        ById(claim.NegotiationId) & Builders<Negotiation>.Filter.Eq(n => n.DispatchLeaseToken, claim.Token)
            & new BsonDocument("$expr", new BsonDocument("$gt", new BsonArray { "$" + NextDispatch, Now }));

    private static FilterDefinition<Negotiation> CurrentEvent(DispatchClaim claim) =>
        CurrentLease(claim) & new BsonDocument("$expr", new BsonDocument("$let", new BsonDocument
        {
            { "vars", new BsonDocument("oldest", new BsonDocument("$arrayElemAt", new BsonArray { PendingEvents(), 0 })) },
            { "in", SameEvent("$$oldest", claim) }
        }));

    private static BsonDocument SameEvent(string entry, DispatchClaim claim) =>
        new("$eq", new BsonArray { $"{entry}.{EventIdPath}", Literal(claim.Entry.Envelope.EventId) });

    private static BsonDocument PendingEvents() =>
        new("$filter", new BsonDocument
        {
            { "input", IfNull("$" + Events, new BsonArray()) },
            { "as", "entry" },
            { "cond", new BsonDocument("$eq", new BsonArray { IfNull("$$entry." + Delivered, BsonNull.Value), BsonNull.Value }) }
        });

    private static UpdateDefinition<Negotiation> AppendEvent(
        NegotiationOutboxEntry entry, BsonDocument fields, OfferRevision? offer = null,
        NegotiationActionReceipt? receipt = null)
    {
        var assignments = new BsonDocument(fields.Select(field => new BsonElement(field.Name, Literal(field.Value))))
            .Add(Events, Append(Events, entry.ToBsonDocument()))
            .Add(NextDispatch, IfNull("$" + NextDispatch, Now));
        if (offer is not null)
            assignments.Add(nameof(Negotiation.Offers), Append(nameof(Negotiation.Offers), offer.ToBsonDocument()));
        if (receipt is not null)
            assignments.Add(nameof(Negotiation.ActionReceipts),
                Append(nameof(Negotiation.ActionReceipts), receipt.ToBsonDocument()));
        return SetFields(assignments);
    }

    private static UpdateDefinition<Negotiation> SetFields(params BsonDocument[] stages) =>
        Builders<Negotiation>.Update.Pipeline(stages.Select(fields => new BsonDocument("$set", fields)).ToArray());

    private static BsonDocument Append(string field, BsonDocument entry) =>
        new("$concatArrays", new BsonArray { IfNull("$" + field, new BsonArray()), Literal(new BsonArray { entry }) });

    private static BsonDocument IfNull(string field, BsonValue fallback) => new("$ifNull", new BsonArray { field, fallback });
    private static BsonDocument Literal(BsonValue value) => new("$literal", value);
    private static BsonDocument TimeFromNow(TimeSpan delay) => new("$add", new BsonArray { Now, (long)delay.TotalMilliseconds });
}
