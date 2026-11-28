# TaskMaster Booking Reviews Specification

Status: **Implemented and verified - all five tasks complete, including
real-stack end-to-end verification and additive rollout checks.**

Implementation checklist: [TaskMaster Review Tasks](TASKMASTER_REVIEWS_TASKS.md).

## 1. Outcome and scope

The user who requested a job can optionally review its TaskMaster after the
booking is complete, from the booking details where they view proof of work.
Reviews are visible on the TaskMaster's profile.

Confirmed rules:

- One review per completed booking, written only by its original requester.
- Rating is an integer from 1 through 5.
- A 1-star or 5-star rating requires a non-blank written comment.
- Comments are optional for 2-, 3-, and 4-star ratings.
- Reviewing is optional and never gates payment, escrow release, or completion.
- No review editing/deletion, TaskMaster replies, or moderation UI in this version.

Persistence, service validation, the review HTTP API, the requester booking
details form, and the profile review UI below are implemented.
"Public" means visible to anyone who
can view the existing TaskMaster profile; this feature does not introduce
anonymous access to authenticated pages.

## 2. Current implementation

| Area | Current behavior / integration point |
|---|---|
| Booking ownership | `calendar-service\Model\Booking.cs` stores the requester, TaskMaster ID/owner, status, and proof URL. |
| Booking HTTP API | `calendar-service\Controllers\BookingController.cs` restricts individual booking reads to booking parties/admins. |
| Booking wire model | `calendar-service\Contracts\BookingResponse.cs` maps persisted booking fields explicitly. |
| Requester details | `/booking/:id/details` renders `frontend\ui\containers\BookingDetails.tsx`, which reuses `BookingDetailsModal` from `MyCalendar.tsx`. |
| Proof viewing | The shared modal shows an authenticated proof link for `IMPLEMENTED` and `COMPLETED` bookings using `openAuthenticatedFile`. |
| Proof submission | `SubmitProof.tsx` saves proof and requests asynchronous escrow release. Review submission must not join that flow. |
| Profile | `/product/:id` loads `Product.tsx` and `components\product-page\index.tsx`; `useTaskMasterReviews` independently loads the summary and paged reviews. |
| Existing rating | Product-service's `TaskMaster.rating` remains on result cards and in existing search behavior; profiles now show the separate booking-review summary. |
| BFF | `frontend\routes\calendar.js` proxies `/calendar-service/*` to calendar-service with that prefix removed. |

Existing model comments mention historical invoice/payment behavior. Eligibility
uses the persisted `COMPLETED` state, not those comments or proof upload alone.

## 3. Eligibility and validation

The server accepts a review only when all of these are true:

1. The caller has a valid authenticated identity.
2. The booking exists, and the caller matches its original requester using the
   existing username normalization/comparison rules.
3. Booking status is exactly `COMPLETED`.
4. The booking has a non-blank stored proof URL.
5. No review has already been saved, except an identical retry as defined below.

The TaskMaster, unrelated users, and administrators acting as administrators
cannot submit on the requester's behalf. Do not trust a client-supplied requester,
TaskMaster ID, completion flag, proof URL, or review timestamp.

Validate the payload on both client and server; the server is authoritative:

- `rating` must be a JSON integer in `[1, 5]`; reject missing, null, fractional,
  string, boolean, and out-of-range values.
- `comment` may be omitted or null; otherwise it must be a string.
- Trim leading/trailing whitespace. Normalize an empty result to null.
- A normalized null comment is invalid for ratings 1 and 5.
- Maximum normalized comment length: 2,000 UTF-16 code units, consistent between
  JavaScript and .NET. Reject rather than truncate.
- Render comments as plain text, never HTML or executable Markdown.

There is no review deadline and no requirement to prove that the file was opened.
Viewing/downloading proof remains independent of submitting a review. Completed
legacy bookings with proof are eligible; bookings without proof are not
backfilled or granted an exception.

## 4. Ownership, persistence, and concurrency

Calendar-service owns the authoritative review because it owns the booking and
its eligibility. Store one optional embedded `Review` in the existing `Booking`
document, not a second independently committed record:

| Field | Type | Source |
|---|---|---|
| `Review.Id` | Stable UUID string | Generated server-side on the winning submission |
| `Review.Rating` | Integer | Validated request |
| `Review.Comment` | Nullable string | Normalized request |
| `Review.CreatedAt` | UTC timestamp | Server clock |

The booking already supplies requester and TaskMaster identity. Do not duplicate
client-supplied identity inside the review.

Persist with a conditional Mongo update matching booking ID, requester,
`COMPLETED`, proof eligibility, and missing/null review. Set only the review field;
never replace a stale booking document or alter payment/saga fields.

- Concurrent submissions must produce exactly one stored review.
- An identical normalized retry by the same requester returns the existing review
  with `200 OK`, including after a lost response.
- A retry with different content returns `409 Conflict`; it is not an edit.
- After a failed conditional Mongo update, refetch the Booking record and classify the actual outcome
  without disclosing booking content to unauthorized callers.
- Existing bookings with a missing review deserialize as unreviewed.
- Payment-result replay/reconciliation must preserve any saved review.

Add a partial compound index for review reads by `TaskMasterId`, descending
`Review.CreatedAt`, and descending booking `_id`, restricted to reviewed documents.
Use the Mongo field names actually emitted by the existing serializer.

Task 1 implements this in `BookingReviewService`, with real MongoDB concurrency,
eligibility-race, legacy-document, index, and payment-replay tests. Review creation
timestamps use MongoDB's millisecond precision so the first response and retries
agree. The conditional write pins the previously validated non-blank proof URL;
a concurrent proof change fails the write and triggers a refetch. The partial
index `taskmaster_reviews_newest` is created when the service is first resolved.
Existing timetable responses explicitly exclude saved reviews.

No product database access from calendar-service, no calendar database access
from product-service, and no new Kafka topics or review projections are required.

## 5. HTTP contracts

All routes below require a valid authenticated identity. Authentication must be
enforced explicitly using the service's existing identity mechanism; merely
passing through JWT middleware is not authorization.

### Submit a review

```http
POST /calendar-service/api/booking/{bookingId}/review
Authorization: Bearer <token>
Content-Type: application/json

{
  "rating": 5,
  "comment": "Arrived on time and completed the repair carefully."
}
```

Downstream route: `POST /api/booking/{bookingId}/review`.
Use a dedicated review controller/service rather than expanding booking/payment
orchestration in `BookingController`.

Successful first submission: `201 Created`. Identical retry: `200 OK`.
Both return the same private review shape:

```json
{
  "id": "server-generated-review-id",
  "rating": 5,
  "comment": "Arrived on time and completed the repair carefully.",
  "createdAt": "2026-11-17T03:30:00Z"
}
```

| Status | Meaning |
|---|---|
| `400` | Malformed booking ID/body or invalid rating/comment; identify the invalid field. |
| `401` | Missing/invalid authenticated identity. |
| `403` | Existing booking, but caller is not its original requester. |
| `404` | Well-formed booking ID does not exist. |
| `409` | Booking not eligible, or a different review already exists. |

Use the repository's error response conventions. Authorization precedes
eligibility/duplicate disclosures for an existing booking.

Extend authorized booking responses with nullable `review` using the shape above,
including on reload. Preserve existing booking response and payment fields.
Do not expose reviews through public timetable booking DTOs accidentally.

### Read profile reviews and summary

```http
GET /calendar-service/api/taskmasters/{taskMasterId}/reviews?page=1&pageSize=10
Authorization: Bearer <token>
```

Downstream route: `GET /api/taskmasters/{taskMasterId}/reviews`.

```json
{
  "items": [
    {
      "id": "server-generated-review-id",
      "rating": 5,
      "comment": "Arrived on time and completed the repair carefully.",
      "createdAt": "2026-11-17T03:30:00Z"
    }
  ],
  "page": 1,
  "pageSize": 10,
  "totalCount": 1,
  "averageRating": 5.0
}
```

- Sort newest first by review creation time, then booking `_id` descending.
- Defaults: page 1, page size 10. Accept page 1-1,000 and page size 1-50;
  invalid values/IDs return `400`. A valid page beyond available results is empty.
- Aggregate average/count across all saved reviews for this TaskMaster, not just
  the current page. One indexed aggregation produces the bounded page and summary.
- No reviews: `items: []`, `totalCount: 0`, `averageRating: null`.
- A well-formed ID with no matching reviews also returns that empty response.
  Existing product lookup remains responsible for profile existence.
- Return only the explicit review fields above. Do not return requester identity,
  booking ID, proof URL, job description, payment data, or whole booking documents.
- Page-number pagination may shift under concurrent new reviews; stable ordering
  is required, but snapshot pagination is not part of this version.

## 6. Frontend behavior

### Requester booking details

Place a "Review this TaskMaster (optional)" section near the proof link in
`BookingDetailsModal`, not in the file/blob viewer.

- Show the form only for the actual authenticated requester of an eligible,
  unreviewed booking. `viewer="requester"` alone is not proof of identity.
- Use an accessible labeled 1-5-star/radio control with keyboard support.
- Label the comment required for 1 or 5 stars, optional for 2-4.
- Switching to 1/5 without a comment prevents submission and explains why;
  switching ratings preserves any typed comment.
- Show the length limit and inline validation. Disable submission while saving.
- On success, show the saved read-only review and update local booking state.
- On validation/network failure, preserve input and allow retry. A conflicting
  saved review triggers an authorized refresh, not an overwrite.
- Reopening/reloading shows the stored review and no second form.
- TaskMasters may see the saved review read-only in their booking details.
- Proof remains viewable when reviewing fails or is skipped.
- While release is processing (`IMPLEMENTED`), show no review form; reopening
  after `COMPLETED` enables it. Do not introduce payment polling for reviews.

### TaskMaster profile

Load review data separately from the product details using a typed frontend API
module and the existing BFF calendar prefix.

- Show "Customer reviews", newest-first reviews, and pagination.
- Show stars, comment if present, date, and a neutral "Verified requester" label.
- Show the saved-review average rounded to one decimal and review count.
- With no reviews, show "No reviews yet", never a fabricated zero-star average.
- Replace the profile's existing unlabeled rating badge with this customer-review
  summary so historical `TaskMaster.rating` is not presented as verified feedback.
- If reviews fail to load, show a retryable reviews error while leaving profile
  content, booking actions, and proof flows functional.
- Prevent stale responses from showing one TaskMaster's reviews on another profile.

Search/card rating data and ordering remain unchanged in this version. Do not
write customer-review averages into `TaskMaster.rating`, or silently change
rating filters, facets, caches, MCP output, or AI matching. This intentionally
leaves the existing discovery rating separate from the profile's explicitly
labeled customer-review summary; unifying them requires a separate proposal.

## 7. Safety, rollout, and exclusions

- Additive schema only: no reset, synthetic reviews, or migration of existing
  product ratings into reviews.
- Do not log review text, request bodies, tokens, or proof contents.
- Public review DTOs remain distinct from private booking DTOs.
- Review persistence does not publish payment requests or modify the ledger,
  outbox, escrow, booking status, or payment contract assemblies.
- Deployment order: calendar API/schema/index support, then frontend.
  Roll back frontend first; preserve saved review documents.
- Account/profile deletion, anonymization, and retention policies are not changed.
  Saved reviews remain attached to their original booking/profile ID, never a
  recreated profile with the same username. Do not describe the absence of an
  end-user delete button as a legal retention requirement.
- Out of scope: attachments on reviews, helpful votes, replies, moderation UI,
  reminders/notifications, review edits/deletes, anonymous access, discovery
  ranking changes, and mandatory requester approval of escrow release.

## 8. Acceptance criteria

1. An original requester can save one review for a completed booking with proof.
2. Blank/whitespace comments are rejected for 1/5, accepted for 2/3/4, consistently
   on client and server. Rating type/range and comment length are enforced.
3. Anonymous callers, unrelated users, TaskMasters, and admins without requester
   ownership cannot create a review, even through direct API calls.
4. Non-completed bookings and bookings without proof cannot be reviewed.
5. Concurrent requests save exactly one review; identical retries are safe and
   different-content retries never edit it.
6. Reloading preserves the review; proof viewing and payment behavior are unchanged.
7. Profile reviews are correctly scoped/paginated; summary counts each review once,
   is not page-dependent, and excludes legacy product ratings.
8. Public responses expose no booking, proof, payment, or requester identity data.
9. Review-service failures do not block profile viewing, booking, proof access,
   or financial completion.

Verification: all 241 calendar tests (including seven real MongoDB tests), 55
affected React/Jest tests, and four real-stack Chromium review scenarios pass.
Calendar/frontend builds and the existing E2E TypeScript check also pass.
`e2e\tests\taskmaster-reviews.spec.ts` covers real asynchronous escrow completion,
proof upload/opening, optional/extreme reviews, reloads, safe retries/conflicts,
unauthorized callers, skipped reviews, profile summaries/paging/privacy, and
isolated review-network failures. The MongoDB tests verify compatibility with
pre-existing documents missing `Review`, actual conditional-write concurrency,
the read index, and payment-result preservation. Deployment details and existing
build warnings are recorded in task 5 of the implementation checklist.
