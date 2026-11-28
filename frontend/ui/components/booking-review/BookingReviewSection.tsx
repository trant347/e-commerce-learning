import * as React from 'react';
import { Booking, BookingService } from '../../api/bookingServices';
import { ReviewService } from '../../api/reviewServices';

export default function BookingReviewSection({
    booking,
    username,
    onUpdated,
    renderActions,
}: {
    booking: Booking;
    username: string;
    onUpdated: (booking: Booking) => void;
    renderActions: (submission: { formId: string; pending: boolean } | null) => React.ReactNode;
}) {
    const [rating, setRating] = React.useState<number | null>(null);
    const [comment, setComment] = React.useState('');
    const [pending, setPending] = React.useState(false);
    const [attempted, setAttempted] = React.useState(false);
    const [error, setError] = React.useState<string | null>(null);
    const active = React.useRef(false);
    const saving = React.useRef(false);
    const commentId = React.useId();
    const ratingId = React.useId();
    const formId = React.useId();

    React.useEffect(() => {
        active.current = true;
        return () => { active.current = false; };
    }, []);

    const normalizedComment = comment.trim();
    const required = rating === 1 || rating === 5;
    const ratingError = attempted && rating === null ? 'Choose a rating from 1 to 5.' : null;
    const commentError = normalizedComment.length > 2000
        ? 'Comment must be no more than 2,000 characters.'
        : required && !normalizedComment
            ? 'A comment is required for 1-star and 5-star ratings.'
            : null;

    const submit = async (event: React.FormEvent) => {
        event.preventDefault();
        setAttempted(true);
        if (saving.current || rating === null || commentError) return;

        saving.current = true;
        setPending(true);
        setError(null);
        try {
            const review = await ReviewService.submit(booking.id, {
                rating,
                comment: normalizedComment || null,
            });
            if (active.current) onUpdated({ ...booking, review });
        } catch (err) {
            if (!active.current) return;
            if (err?.response?.status === 409) {
                try {
                    const refreshed = await BookingService.get(booking.id);
                    if (active.current) {
                        setError(refreshed.review ? null : 'This booking is no longer eligible for a new review.');
                        onUpdated(refreshed);
                    }
                } catch {
                    if (active.current) setError('Unable to refresh the booking after a review conflict. Please try again.');
                }
            } else {
                const data = err?.response?.data;
                const fieldErrors = data?.errors;
                const messages = fieldErrors && typeof fieldErrors === 'object'
                    ? Object.values(fieldErrors).reduce<string[]>((result, value) =>
                        Array.isArray(value) ? result.concat(value.filter(item => typeof item === 'string')) : result, [])
                    : [];
                setError(messages.length ? messages.join(' ') : data?.error ?? 'Unable to save your review. Please try again.');
            }
        } finally {
            saving.current = false;
            if (active.current) setPending(false);
        }
    };

    if (booking.review) {
        return (
            <>
                <section aria-label="Saved review" style={{ marginTop: '16px' }}>
                    <h4>Saved review</h4>
                    <p aria-label={`${booking.review.rating} out of 5 stars`}>
                        {'\u2605'.repeat(booking.review.rating)}{'\u2606'.repeat(5 - booking.review.rating)}
                    </p>
                    {booking.review.comment && <p style={{ whiteSpace: 'pre-wrap' }}>{booking.review.comment}</p>}
                    <time dateTime={booking.review.createdAt}>
                        {new Date(booking.review.createdAt).toLocaleDateString()}
                    </time>
                </section>
                {renderActions(null)}
            </>
        );
    }

    if (!username || username.trim().toLowerCase() !== booking.requesterUsername
        || booking.status !== 'COMPLETED' || !booking.proofFileUrl?.trim()) return <>{renderActions(null)}</>;

    return (
        <>
            <section aria-label="Review this TaskMaster (optional)" style={{ marginTop: '16px' }}>
                <h4>Review this TaskMaster (optional)</h4>
                <form id={formId} onSubmit={submit} noValidate aria-busy={pending}>
                    <fieldset disabled={pending} aria-describedby={ratingError ? `${ratingId}-error` : undefined}>
                        <legend>Rating</legend>
                        {[1, 2, 3, 4, 5].map(value => (
                            <label key={value} style={{ marginRight: '10px' }}>
                                <input
                                    type="radio"
                                    name={ratingId}
                                    value={value}
                                    checked={rating === value}
                                    aria-label={`${value} ${value === 1 ? 'star' : 'stars'}`}
                                    onChange={() => setRating(value)}
                                />
                                <span aria-hidden="true">{value} {'\u2605'}</span>
                            </label>
                        ))}
                    </fieldset>
                    {ratingError && <p id={`${ratingId}-error`} role="alert">{ratingError}</p>}
                    <label htmlFor={commentId}>
                        Comment ({required ? 'required for 1 or 5 stars' : 'optional'})
                    </label>
                    <textarea
                        id={commentId}
                        value={comment}
                        onChange={event => setComment(event.target.value)}
                        disabled={pending}
                        required={required}
                        aria-invalid={!!commentError}
                        aria-describedby={`${commentId}-length${commentError ? ` ${commentId}-error` : ''}`}
                        rows={4}
                        style={{ display: 'block', width: '100%', boxSizing: 'border-box' }}
                    />
                    <small id={`${commentId}-length`}>{normalizedComment.length}/2,000 characters (after trimming)</small>
                    {commentError && <p id={`${commentId}-error`} role="alert">{commentError}</p>}
                    {error && <p role="alert">{error}</p>}
                </form>
            </section>
            {renderActions({ formId, pending })}
        </>
    );
}
