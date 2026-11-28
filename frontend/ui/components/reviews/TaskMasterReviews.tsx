import * as React from 'react';
import styled from 'styled-components';
import { TaskMasterReviewsResponse } from '../../api/reviewServices';

export interface ReviewReadState {
    data?: TaskMasterReviewsResponse;
    loading?: boolean;
    error?: string;
}

export function CustomerReviewSummary({ data, loading, error }: ReviewReadState) {
    return (
        <div aria-label="Customer review summary">
            <strong>Customer reviews: </strong>
            {loading ? 'Loading...' : error || !data ? 'Unavailable'
                : data.totalCount === 0 ? 'No reviews yet'
                    : data.averageRating == null ? 'Unavailable'
                    : `${data.averageRating.toFixed(1)} out of 5 (${data.totalCount} ${data.totalCount === 1 ? 'review' : 'reviews'})`}
        </div>
    );
}

export default function TaskMasterReviews({
    data,
    loading,
    error,
    onRetry,
    onPageChange,
}: ReviewReadState & {
    onRetry?: () => void;
    onPageChange?: (page: number) => void;
}) {
    return (
        <section aria-label="Customer reviews">
            <h3>Customer reviews</h3>
            {loading ? <p role="status">Loading customer reviews...</p>
                : error ? <div role="alert">
                    <p>{error}</p>
                    <button type="button" onClick={onRetry}>Retry reviews</button>
                </div>
                    : data && (
                        <>
                            {data.totalCount === 0 ? <p>No reviews yet</p> : (
                                <>
                                    <p>Newest first</p>
                                    {data.items.length === 0 && <p>No reviews on this page.</p>}
                                    <ReviewList>
                                        {data.items.map(review => (
                                            <li key={review.id}>
                                                <div aria-label={`${review.rating} out of 5 stars`}>
                                                    <span aria-hidden="true">
                                                        {'\u2605'.repeat(review.rating)}{'\u2606'.repeat(5 - review.rating)}
                                                    </span>
                                                </div>
                                                <small>
                                                    Verified requester
                                                    {' \u00b7 '}
                                                    <time dateTime={review.createdAt}>
                                                        {new Date(review.createdAt).toLocaleDateString()}
                                                    </time>
                                                </small>
                                                {review.comment && <p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{review.comment}</p>}
                                            </li>
                                        ))}
                                    </ReviewList>
                                </>
                            )}
                            {(data.totalCount > data.pageSize || data.page > 1) && (
                                <Pagination aria-label="Review pages">
                                    <button type="button" disabled={data.page <= 1} onClick={() => onPageChange?.(data.page - 1)}>
                                        Previous reviews
                                    </button>
                                    <span>Page {data.page}</span>
                                    <button
                                        type="button"
                                        disabled={data.page >= 1000 || data.page * data.pageSize >= data.totalCount}
                                        onClick={() => onPageChange?.(data.page + 1)}
                                    >
                                        Next reviews
                                    </button>
                                </Pagination>
                            )}
                        </>
                    )}
        </section>
    );
}

const ReviewList = styled.ul`
    list-style: none;
    margin: 0;
    padding: 0;

    & > li {
        padding: 16px 0;
        border-bottom: 1px solid #ddd;
    }
`;

const Pagination = styled.nav`
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 12px;
    margin-top: 16px;
`;
