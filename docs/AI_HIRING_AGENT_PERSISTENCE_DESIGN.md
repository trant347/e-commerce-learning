# AI Hiring Agent - Persistence and Recovery Design

> Status: **AH-10.1–10.4 negotiation persistence, dispatch, and notifications implemented.**
>
> The AI event consumer and AH-21 booking conversion,
> transactions, slot claims, and deployment changes remain planned.
>
> References: [spec sections 15-16](AI_HIRING_AGENT_SPEC.md#15-events-and-resumption)
> and [implementation backlog](AI_HIRING_AGENT_TASKS.md).

## 1. Current implementation and invariants

- `NegotiationRepository` stores each negotiation and its immutable `Offers` in
  one document. Offer appends and status-only writes match the expected current
  offer version and status. There is no separate negotiation version counter.
- `BookingService.AcceptAsync` currently checks availability, changes the booking,
  and auto-declines overlapping pending bookings through separate operations.
  Its unique indexes protect equal starting slots, not every hour of overlapping
  multi-hour ranges. This is not the future cross-document conversion boundary.
- `IMongoDBService` currently exposes collections, not a transaction/session
  boundary. `docker-compose.yml` configures standalone MongoDB, not a replica set.
  AH-21 must change both before using the transaction design below.

Negotiations own terms before conversion. Open negotiations, including `AGREED`
ones, never reserve time. Direct pending bookings also do not reserve occupied
slots; preserve their existing requester/TaskMaster duplicate-request rules.

Conversion creates an `ACCEPTED`, unfunded booking from the agreed immutable
revision. Copy its schedule, duration, and rate, then freeze `AgreedAmount` and
`AgreedCurrency` with `FixAgreedPrice(agreedCurrency)`, including two-decimal
midpoint-to-even rounding. After commit, that booking owns payment terms. The
negotiation remains immutable provenance: neither later negotiation operations
nor direct-booking endpoints may reprice the converted booking. No payment or
escrow operation is part of conversion.

## 2. AH-10: transition and embedded event outbox

Use the embedded negotiation outbox `PendingEvents`. Each entry
contains the immutable AH-10 event envelope/payload and separate mutable dispatch
metadata. Store the stable `eventId`, UTC occurrence time, Kafka key
(`negotiationId`), and applicable correlation metadata with the transition.
Credentials never belong in the document or event.

The repository boundary must be **one document write**, not a domain update
followed by an outbox insert:

| Transition | Contents of the same atomic write |
|---|---|
| Unsent draft creation | Negotiation, revision 1, current-offer fields and initial state; no event |
| Initial offer send | `OFFERED`, first-send marker, refreshed aggregate expiry, update time, and one `NEGOTIATION_OFFERED` outbox entry; approved sends also save the action receipt |
| Offer append | Expected ID/version/status and existing history/cap guards; push the next revision and its event; advance pointer, version, status, expiration, and timestamp |
| Agreement, decline, cancellation, expiry | Expected ID/version/status; change status/timestamp and append its event without changing terms, history, or offer version |
| Request approval | Status and update time only; no event |

The guarded writes commit each event with its transition; there is no
follow-up enqueue. A rejected precondition or invalid transition writes
neither business state nor event. No-op requests do not create events.

Use acknowledged, journaled writes for these boundaries; on a replica set use
majority write concern as well. Never dispatch an event from an unacknowledged
in-memory result. Resolve uncertain writes with a primary receipt lookup, using
majority read concern on a replica set.

When AH-09 supplies an actor-scoped action/idempotency key, include its successful
mutation receipt, its event ID, and canonical argument fingerprint in this same
insert/update. A matching replay resolves the same receipt (and event ID) and
returns the existing MCP result; different arguments under the same key are
rejected. For initial creation, enforce key uniqueness across
negotiations with a unique sparse multikey index on a scalar, actor-scoped receipt
key. Also guard against duplicate keys inside one document: multikey uniqueness
alone does not enforce that. A losing create reloads the committed receipt
instead of creating another negotiation.

The AH-09 approved cancellation slice uses this index across existing
negotiations as well. The same update checks exact requester, offer version,
status, offer expiration, and authorization expiration; it saves `CANCELLED`
and the original result (negotiation ID, offer version, status and update time)
with the event and receipt. The fingerprint binds the tool name and the canonical
negotiation ID, expected offer version, and expected status. Receipts do not
store either credential or appear in requester/TaskMaster REST responses.

The requester counteroffer handlers share that receipt index and conditional
write. Accept and decline update status/timestamp and save the event and receipt.
Revise also checks the history and revision cap, appends the next immutable
offer, and updates the current offer pointer, version and expiry in the same write.
The previous and replacement offers must still be unexpired when the revision
is saved. A replay requires fresh matching authorization and returns the
original receipt, not the negotiation's latest state. Cross-tool reuse of an
actor's action ID fails even when the operation targets the same record.

The initial approved send also uses the shared receipt index. Its conditional
update checks exact requester, expected version, `AWAITING_REQUESTER_APPROVAL`,
an unset `FirstSentAtUtc`, and that both authorization and the approved fresh
expiry are still current. The previous draft expiry does not gate the send.
The update commits `OFFERED`, `FirstSentAtUtc`, `UpdatedAt`, the authoritative
aggregate `ExpiresAt`, the outbox entry, and the receipt containing that event
ID without modifying the offer history. The manual send persists the same event
without a receipt or agent correlation. The event uses stored participant
identifiers and carries the current offer ID and refreshed expiry; the approved
path gets its action ID and optional run ID from validated delegation, not
tool arguments. `traceparent` is stored separately from the wire envelope.
A matching approved replay resolves the original receipt without rewriting the
send marker, expiry, or event. The fingerprint binds the tool, canonical ID,
expected version/status, and normalized fresh expiry.

Subsequent revisions and status changes carry the current offer ID, aggregate
expiry, and `wasSent` in the v1 payload. `wasSent` is based solely on stored
`FirstSentAtUtc`, is false for unsent or unknown legacy state, and must gate any
future TaskMaster notification. It does not suppress the domain event itself
when a requester cancels or an unsent record expires. A later requester
revision is another `NEGOTIATION_OFFERED` event with a new offer revision and
event ID; it never changes `FirstSentAtUtc`. No historical events are synthesized.

Generate candidate event/offer IDs once per logical attempt and reuse them on
driver retries. After a successful but unacknowledged write, resolve the receipt
before attempting another transition. When no idempotency key exists, a stale
expected state is a conflict, not permission to repeat the transition on a newer
state. Previously committed event IDs are never regenerated.

The dispatcher takes one durable, renewable dispatch lease per negotiation so
another service replica can resume after lease expiry. Only the oldest pending
entry may be sent; acknowledge that exact event only after Kafka confirms
publication, guarded by the lease owner. Dispatch writes change only dispatch
metadata, not domain status, offer version, terms, or the domain `UpdatedAt`.
On a replica set, use primary/majority reads and majority journaled lease writes
before publishing, so an event is not sent from state that can still roll back.
Keep committed event payloads and offer history intact; do not add a TTL index
to negotiations.

Calendar polls the partial `negotiation_dispatch_due` index in bounded batches.
`NextDispatchAtUtc` is absent on negotiations with no undelivered events. It
represents when the oldest pending event can be claimed, the current retry
deadline, or the current lease expiry when a lease token is present. Appends
initialize a missing timestamp in the same write but never shorten a lease or
retry delay. Kafka confirmation permits a fenced write that marks only the
oldest entry delivered, then schedules the next pending entry or removes the
timestamp if drained. MongoDB time governs lease acquisition, renewal and
acknowledgment; keep worker and database clocks synchronized for timely polling.

For rollout, provision `negotiation-events` (Compose `kafka-init` does this)
and stop old Calendar writers before starting this version. Old writers do not
maintain the scheduling field. Before polling, each worker startup runs an
idempotent recovery pass that schedules negotiations already holding
undelivered entries but missing the timestamp. This pass can scan the
collection; normal polls never run it. After restoring such older data,
restart Calendar to rerun recovery. Recovery never rewrites an envelope or
resends an entry already marked delivered.

Publishing and recording delivery cannot be one MongoDB/Kafka transaction.
Delivery is therefore at least once: a crash after publish but before delivery
acknowledgment can cause the same event to be published again. Preserve its ID,
key, payload, and `traceparent` on retry. An in-flight Kafka send can also finish
after a worker loses its lease; fencing prevents a stale MongoDB acknowledgment,
not a late duplicate on the broker. AI consumers will deduplicate by `eventId`;
Notification Service deduplicates by `(eventId, normalized recipient)`. AI resumption
re-fetches authoritative state, so duplicate or stale wake-ups cannot rewind a run.
`negotiationVersion` remains the current offer revision and can repeat across
status-only events; it is not an event-deduplication or unique ordering counter.

Notification Service uses the separate `notification-service-negotiation-events-v1`
group. Each recipient's row in the existing inbox has a deterministic MongoDB
`_id` derived from the event ID and normalized recipient. Its uniqueness and
majority-journaled insert make concurrent retries and partial two-recipient
replay safe without migrating legacy rows. The consumer commits only after every
intended row is durable or Kafka confirms publication of an invalid record to
`negotiation-events.notification.dlq`. Provision the DLQ with Compose `kafka-init`
before starting the consumer. A failed write, DLQ publication, or commit causes
retry without advancing past that offset. The DLQ retains the original record
and trace headers and adds its source position and failure reason; restrict access
as for the source topic. A DLQ write can be repeated after an offset-commit failure.

The existing SSE stream sends a best-effort update only for a newly inserted
row. If the browser is disconnected or the service stops after persistence but
before streaming, reloading the inbox retrieves the saved notification. SSE
does not provide exactly-once delivery or historical replay.

## 3. AH-21: one transaction for agreement-to-booking conversion

Use a MongoDB multi-document transaction in calendar-service's `BookingsDB`.
All calendar replicas must use the same deployment. No cross-service database
access, distributed payment transaction, or process-local lock is involved.

### Persisted records and uniqueness

The proposed records below must be created/indexed before enabling conversion:

| Record | Purpose and constraint |
|---|---|
| Negotiation | Guard agreed offer ID/version/status; set `BOOKING_CREATED` and `BookingId`; append the booking-created outbox entry and applicable action receipt |
| Booking | Store the source `NegotiationId`, accepted/unfunded state, and frozen server-owned terms |
| `BookingSlotClaim` | One occupied UTC hour per booking; unique `(TaskMasterId, HourStartUtc)`, plus a booking-ID lookup for cleanup |
| `BookingScheduleFence` | One small document per TaskMaster, keyed by TaskMaster ID; a transaction writes its internal epoch before schedule-dependent reads |

Store converted bookings' `NegotiationId` as a nonempty canonical string. Use a
**partial unique index** with a string-type filter so missing/null values on
legacy/direct bookings are excluded. Do not use an unconditional unique index
that permits only one legacy booking without a negotiation.

Claims cover every hour in the half-open range
`[SlotStart, SlotStart + DurationHours)`, not only its start. Adjacent ranges do
not conflict. Keep claims while the booking occupies time under the existing
`ACCEPTED`, `IN_PROGRESS`, `IMPLEMENTED`, and `COMPLETED` rules. Do not create
claims for negotiations, `AGREED` offers, or `PENDING` bookings.

Both conversion and direct acceptance must use the same transactional repository
boundary and claim collection. The schedule fence also coordinates pending-booking
creation: each such transaction writes the fence before checking occupancy and
inserting a pending booking. This does **not** reserve a slot for pending work.
It prevents a concurrent pending insert from escaping the accepting transaction's
auto-decline scan; snapshot reads alone do not prevent that phantom-insert race.
The fence epoch is scheduling coordination, not a second negotiation version.

### Transaction procedure

Authenticate and authorize the caller, bind the original action arguments, and
allocate stable candidate booking/event IDs outside a retryable transaction
callback. Do not publish messages, notify users, or invoke payment APIs from
inside that callback.

Use one shared Mongo client/session, primary reads, snapshot read concern, and
majority journaled write concern. Every participating repository read/write must
receive that session, including overlap queries and sibling updates. A future
unit of work must expose this boundary; composing today's independently executed
methods does not create a transaction.

1. Write the TaskMaster's schedule fence, then load the negotiation and existing
   conversion/action receipt inside the transaction. For a committed replay,
   verify actor and argument fingerprint and return the existing frozen booking.
   Do not reject that replay merely because the original offer has since expired.
2. For a new conversion, validate the expected `AGREED` offer/version, both
   parties' agreement to those exact terms, current expiration, and applicable
   authorization/approval. Use only the server-side agreed revision.
3. Re-check occupancy and insert all hourly claims. Any conflicting hour rejects
   the entire conversion; never keep the other hours as a partial reservation.
4. Insert the accepted/unfunded booking, freezing its price as described above.
   Transaction retries may reconstruct an uncommitted candidate, but must never
   recompute or overwrite an already committed booking's payment terms.
5. Match negotiation ID, expected offer version/status, and an absent booking
   link; set its booking ID/status/timestamp and append
   `NEGOTIATION_BOOKING_CREATED` plus the applicable receipt. Do not append an
   offer revision or increment the offer version.
6. Conditionally auto-decline overlapping `PENDING` bookings and persist their
   notification intents with those booking updates in this transaction. Preserve
   existing notification contracts. The booking-created domain event supplies
   conversion notifications; do not also send duplicate inline notifications.
7. Commit all writes together. A failed precondition or any failed write aborts
   the whole transaction. Only committed outbox entries become dispatchable.

The booking link, claims, negotiation state, booking, and event consequently
exist together or not at all. The partial unique source-negotiation index
prevents a second booking even when concurrent conversion actions use different
action IDs. Resolve a duplicate link by loading the committed conversion and
validating the request, never by inventing a new booking or changing its terms.

Direct acceptance uses the same fence/claim transaction while retaining its
TaskMaster authorization and legacy pricing behavior. Its acceptance and
auto-decline notification intents must also be durable, rather than external
side effects between database writes. Every occupancy-removing path must join
the boundary too: immediate accepted-booking cancellation, approved-refund
result application, and any allowed booking cleanup must update booking state
and claims together. A refund request alone must not release claims.

## 4. Failure and retry rules

| Failure point | Required recovery |
|---|---|
| Before an AH-10 document write commits | Neither transition nor outbox entry exists; retry with original arguments/preconditions |
| After AH-10 commit, before the response | Resolve the receipt/state; do not append another revision or event |
| Between AH-21 writes, before commit | Abort or crash recovery rolls back all transaction writes; no orphan booking, link, claim, or event survives |
| Transient transaction write conflict | Bounded retry of the entire transaction with the same logical IDs; reload state and revalidate the original preconditions |
| Occupied-hour uniqueness conflict | Abort and return a typed slot conflict; do not change agreed terms, negotiation status, or occupied ranges |
| Unknown transaction commit result | Retry commit on the same transaction using driver-supported handling; do not immediately rerun business logic or compensate |
| Commit outcome still unresolved at the request deadline | Return a retryable/uncertain result, not success or a definitive failure; resolve via the original action key and unique negotiation link on retry |
| Commit succeeded but response was lost | Return the existing authorized booking/receipt without a second event, claim set, or price calculation |
| Kafka publish succeeded but dispatch acknowledgment failed | Redeliver the same event ID; consumer inbox/deduplication handles it |

Reads that do not yet find a receipt after an uncertain commit are not proof that
the original transaction aborted. Any retry must retain its original identity
and uniqueness/precondition guards. Do not delete claims, create a replacement
booking, or initiate money movement to "repair" an unresolved outcome.

## 5. AH-21 deployment and migration gates

MongoDB supports multi-document transactions on replica sets/sharded clusters,
not the current standalone configuration. A single-node replica set is adequate
for development and transaction tests, but provides no high availability.
Production needs an appropriately durable replica-set deployment.

Before conversion is enabled, AH-21 must:

- Configure the replica set, authenticated member communication, connection
  settings, transaction readiness checks, and transaction-capable CI fixtures.
  Coordinate Compose, initialization, environment examples, and ownership checks
  as applicable without expanding any service's logical-database permissions.
- Add session/unit-of-work support to the Mongo abstraction. Create required
  collections and indexes before using transactions. If transaction readiness
  fails, keep conversion disabled; never fall back to sequential non-atomic writes.
- Pause schedule writers during cutover, including acceptance, pending creation,
  cancellations, payment-result occupancy changes, and cleanup. Backfill claims
  for existing occupied bookings and initialize fences. Validate UTC hour
  alignment, duration, and every occupied hour; report legacy overlaps or invalid
  ranges for explicit repair rather than silently rounding or choosing a winner.
- Move all schedule-writing paths and service replicas onto the shared boundary
  before resuming writes and enabling conversion. Old replicas cannot keep using
  the legacy acceptance path alongside claim-based conversion. Cleanup must not
  orphan claims or destroy conversion replay/provenance; resolve its retention
  behavior before enabling conversion-linked bookings.
- Enable conversion only after backfill, unique indexes, outbox delivery, and
  concurrency checks pass. Preserve existing direct-booking behavior otherwise.
  Agent mutations still require the backlog's AH-16/AH-18 approval/policy gates.

AH-05.5 makes none of these deployment or runtime changes.

## 6. Required proof in the implementing tasks

AH-10 must test interruption before/after the atomic write, concurrent
transitions, stable event IDs through publish/ack failures, and distinct
status-only events sharing an offer revision. No committed transition may lack
its event, and no rejected transition may leave an event behind.

AH-21 must use real replica-set-backed repositories and independent service
instances to cover direct acceptance racing conversion, overlapping multi-hour
conversions with different starting hours, adjacent non-overlapping ranges,
same-action retries, changed-argument rejection, and unique-link conflicts.
Inject failures after each transaction write and during commit acknowledgment;
verify no partial state and stable recovery. Also cover pending creation racing
auto-decline, durable notifications, cancellation/refund claim cleanup, multiple
legacy bookings without a negotiation, and immutable converted payment terms.
Existing standalone AH-05 tests do not establish this transaction guarantee.
