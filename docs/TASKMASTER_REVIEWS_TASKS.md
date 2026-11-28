# TaskMaster Review Implementation Tasks

Status: **Tasks 1-4 complete; task 5 not started.**

Source of truth: [TaskMaster Booking Reviews Specification](TASKMASTER_REVIEWS_SPEC.md).
Checked items are implemented and verified; unchecked items describe future work.

Implement in small working increments with focused tests. Keep formatting-only
changes separate. Do not implement review-dependent payment transitions.

## 1. Calendar review model and atomic persistence

- [x] Add the nullable embedded review model to `Booking` and map it explicitly
  into `BookingResponse`; keep older documents readable.
- [x] Add a dedicated review service/interface and register it in calendar-service.
- [x] Implement validation, requester ownership, completed/proof eligibility, and
  a conditional single-document update setting only review fields.
- [x] Implement identical normalized retries and different-content conflicts.
- [x] Add the reviewed-booking read index, using actual persisted field names.
- [x] Preserve review data during booking/payment result replay and reconciliation.
- [x] Add focused persistence/service tests for missing legacy fields, all
  eligibility rules, boundary validation, safe retries, and concurrent submissions.
  Exercise the real Mongo conditional write in an integration test; mocks alone
  do not establish the concurrency guarantee.

**Done when:** one authorized review can be durably saved exactly once without
changing booking/payment state, including under competing submissions.

Verified with the calendar-service suite and calendar-service build. Review data
is excluded from timetable responses. Existing payment updates already set
individual fields, so no financial transition changes were needed.

The `taskmaster_reviews_newest` partial index is created idempotently when
`BookingReviewService` is first resolved. It indexes `TaskMasterId` ascending,
`Review.CreatedAt` descending, and `_id` descending, restricted to documents
whose `Review` is an embedded document. The service's MongoDB account needs the
same index-creation permission used by existing booking indexes.

CI supplies MongoDB 6 for integration tests. Locally, set
`CALENDAR_REVIEW_TEST_MONGO` to an isolated MongoDB 6+ test server connection
string before running `dotnet test` from `calendar-service.Tests`. The tests
create and remove only their unique `calendar_review_test_*` databases. Without
this variable, the MongoDB tests explicitly skip; tests that do not need MongoDB
still run.

## 2. Review HTTP API and profile read model

Depends on task 1.

- [x] Add a dedicated review controller with the write and profile-read routes
  specified in the spec. Explicitly enforce authenticated identities.
- [x] Return the defined status codes and existing-style field errors without
  exposing private booking state to unauthorized callers.
- [x] Add explicit private/public review DTOs; ensure public reads never serialize
  booking entities. Audit timetable mappings for unintended review exposure.
- [x] Implement indexed newest-first paging and an all-review count/average using
  bounded queries, including input limits and the no-reviews response.
- [x] Confirm BFF calendar proxy forwarding for both routes. Change it only if
  required; do not introduce a second browser-facing prefix.
- [x] Add API tests for identity/ownership, invalid payload types, extreme-rating
  comment enforcement, duplicate behavior, profile scoping, ordering, pagination,
  summary correctness, empty results, and public DTO privacy.
- [x] Keep existing `BookingResponseTests` coverage and booking endpoint behavior
  passing after adding the nullable review field.

**Done when:** authenticated clients can submit/read reviews through the BFF, and
public review reads reveal only the specified safe fields.

Verified with 241 passing calendar tests, including seven real MongoDB tests,
and a BFF smoke check covering both routes, bearer headers, the review body,
paging parameters, and upstream statuses. No BFF changes were needed.

## 3. Optional review form beside proof

Depends on task 2.

- [x] Add typed review contracts and API calls under `frontend\ui\api`, reusing the
  bearer-token convention. Extend the frontend booking type with nullable review.
- [x] Integrate the form into the shared `BookingDetailsModal`, checking the actual
  requester identity as well as status/proof/review eligibility.
- [x] Implement accessible stars, conditional required comment, length validation,
  pending state, inline errors, and input preservation.
- [x] Display the saved review read-only and update parent/local booking state.
  Refresh safely on duplicate conflicts and preserve existing proof opening.
- [x] Add Jest tests for 1/5 required comments, 2-4 optional comments, switching
  ratings, invalid length, ineligible/unauthorized viewers, saved-review reload,
  failed submission/retry, and proof access without a review.

**Done when:** a requester can review or simply close the completed booking
details; neither choice changes payment or proof access.

Verified with 36 passing focused Jest tests across `BookingDetailsModal.test.tsx`,
`MyCalendar.test.tsx`, and `reviewServices.test.ts`, and the frontend webpack build
including TypeScript checking. Existing Semantic UI/React `findDOMNode` build
warnings remain. The form preserves failed submissions, refreshes authorized
booking data on conflicts, and ignores responses after unmount or booking/identity
changes. Task 5's real-stack browser verification remains outstanding.

## 4. Public profile reviews and summary

Depends on task 2. May be implemented independently of task 3.

- [x] Load profile reviews independently in `Product.tsx` or a dedicated hook.
- [x] Add a reusable review list with newest-first paging, stars, plain-text
  comments, dates, and the neutral verified-requester label.
- [x] Replace the profile's old rating badge with the labeled customer-review
  average/count; use "No reviews yet" when empty.
- [x] Handle loading, retryable failures, and TaskMaster ID changes without
  blocking profile content or booking actions.
- [x] Leave product rating persistence, result-card ratings, search filters,
  ordering, caches, MCP contracts, and AI matching unchanged.
- [x] Add Jest tests for empty/populated/error states, page-independent averages,
  pagination, plain-text comment rendering, and stale-response isolation.

**Done when:** profile visitors see real booking reviews and their summary, not
historical product ratings presented as customer feedback.

Verified with 21 passing focused Jest tests across `Product.test.tsx`,
`ProductPage.test.tsx`, `TaskMasterReviews.test.tsx`, and `reviewServices.test.ts`,
and the frontend webpack build including TypeScript checking. The dedicated
`useTaskMasterReviews` hook loads independently, resets paging on profile changes,
and ignores stale responses. The reusable list preserves server ordering and
renders comments as plain text. The summary uses the API's all-review count and
average, never the legacy product rating or a page-local average. Profile loading
also ignores stale responses so identity and booking links stay aligned with
reviews. Existing build warnings remain; task 5's real-stack verification is
still outstanding.

## 5. End-to-end verification and rollout

Depends on tasks 3 and 4.

- [ ] Extend the existing Playwright suite with a unique requester and TaskMaster,
  using shared storage-state helpers and the real Compose stack.
- [ ] Exercise the booking through proof and asynchronous completion; poll for
  completion instead of sleeping. Verify review availability only afterward.
- [ ] Reject a blank 1-star review, save a commented extreme rating, reload, and
  verify the same review appears on the correct TaskMaster profile once.
- [ ] Cover a separate 2-4-star review with no comment and a separate booking
  closed without reviewing. Verify completion/proof access remain intact.
- [ ] Verify a non-requester cannot submit directly and repeated submission cannot
  create a second review or alter the saved one.
- [ ] Run affected calendar tests from `calendar-service.Tests`:
  `dotnet test --nologo --verbosity normal`.
- [ ] Run affected React/Jest files from `frontend\ui`:
  `npm test -- <affected-test-files> --ci --colors=false`.
- [ ] Run the existing frontend TypeScript check if configured; otherwise use the
  existing build's type-checking behavior rather than adding new tooling.
- [ ] Build calendar-service:
  `dotnet build calendar-service\calendar-service.csproj` from the repository root.
- [ ] Build the frontend with `npm run build` from `frontend`.
- [ ] Run the affected Playwright spec from `e2e` using
  `npx playwright test tests\<review-spec>.spec.ts` against the real stack.
- [ ] Run configured linters only if present; there is currently no
  repository-configured lint command.
- [ ] Verify additive rollout against an existing unreviewed booking and document
  any operational index/deployment steps discovered during implementation.
- [ ] Update both documents' status only after their acceptance criteria pass.

**Done when:** the spec's acceptance criteria hold end-to-end, old bookings still
work, and review failures have no financial or proof-viewing side effects.
