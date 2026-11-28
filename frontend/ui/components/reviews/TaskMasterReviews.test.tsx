import '@testing-library/jest-dom';
import { fireEvent, render, screen, within } from '@testing-library/react';
import TaskMasterReviews, { CustomerReviewSummary } from './TaskMasterReviews';
import { TaskMasterReviewsResponse } from '../../api/reviewServices';

function page(overrides: Partial<TaskMasterReviewsResponse> = {}): TaskMasterReviewsResponse {
    return {
        items: [
            { id: 'newest', rating: 5, comment: '<script>alert("review")</script>', createdAt: '2030-01-03T12:00:00Z' },
            { id: 'older', rating: 2, comment: null, createdAt: '2030-01-02T12:00:00Z' },
        ],
        page: 1,
        pageSize: 10,
        totalCount: 12,
        averageRating: 4.25,
        ...overrides,
    };
}

test('empty reviews have no fabricated zero-star average or pagination', () => {
    const data = page({ items: [], totalCount: 0, averageRating: null });
    render(<><CustomerReviewSummary data={data} /><TaskMasterReviews data={data} /></>);
    expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('No reviews yet');
    expect(screen.getByRole('region', { name: 'Customer reviews' })).toHaveTextContent('No reviews yet');
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    expect(screen.queryByText(/0.0 out of 5/)).not.toBeInTheDocument();
});

test('renders server-ordered reviews as plain text with stars, dates, and neutral requester labels', () => {
    const data = page();
    const { container } = render(<TaskMasterReviews data={data} />);
    const items = screen.getAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]).toHaveTextContent('<script>alert("review")</script>');
    expect(within(items[0]).getByLabelText('5 out of 5 stars')).toBeInTheDocument();
    expect(within(items[1]).getByLabelText('2 out of 5 stars')).toBeInTheDocument();
    expect(screen.getAllByText(/Verified requester/)).toHaveLength(2);
    expect(container.querySelector('script')).toBeNull();
    expect(container.querySelector('time')).toHaveAttribute('datetime', data.items[0].createdAt);
});

test('uses the all-review average and count rather than averaging the displayed page', () => {
    const { rerender } = render(<CustomerReviewSummary data={page()} />);
    expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('4.3 out of 5 (12 reviews)');
    rerender(<CustomerReviewSummary data={page({
        page: 2,
        items: [{ id: 'last', rating: 1, comment: 'Not great', createdAt: '2030-01-01T12:00:00Z' }],
    })} />);
    expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('4.3 out of 5 (12 reviews)');
});

test('one review uses the singular count label', () => {
    render(<CustomerReviewSummary data={page({ totalCount: 1, averageRating: 3 })} />);
    expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('3.0 out of 5 (1 review)');
});

test('pagination respects page boundaries and requests the selected page', () => {
    const onPageChange = jest.fn();
    const { rerender } = render(<TaskMasterReviews data={page()} onPageChange={onPageChange} />);
    expect(screen.getByRole('button', { name: 'Previous reviews' })).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Next reviews' }));
    expect(onPageChange).toHaveBeenCalledWith(2);
    rerender(<TaskMasterReviews data={page({ page: 2 })} onPageChange={onPageChange} />);
    expect(screen.getByRole('button', { name: 'Next reviews' })).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Previous reviews' }));
    expect(onPageChange).toHaveBeenLastCalledWith(1);
});

test('an empty later page permits navigating back, including after concurrent deletions', () => {
    const onPageChange = jest.fn();
    render(<TaskMasterReviews data={page({ page: 2, items: [], totalCount: 1 })} onPageChange={onPageChange} />);
    expect(screen.getByText('No reviews on this page.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Next reviews' })).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Previous reviews' }));
    expect(onPageChange).toHaveBeenCalledWith(1);
});

test('pagination does not request pages beyond the API limit', () => {
    render(<TaskMasterReviews data={page({ page: 1000, totalCount: 20000 })} />);
    expect(screen.getByRole('button', { name: 'Next reviews' })).toBeDisabled();
});

test('loading and retryable errors are isolated to the review section', () => {
    const onRetry = jest.fn();
    const { rerender } = render(<TaskMasterReviews loading onRetry={onRetry} />);
    expect(screen.getByRole('status')).toHaveTextContent('Loading customer reviews');
    rerender(<TaskMasterReviews error="Unable to load customer reviews." onRetry={onRetry} />);
    expect(screen.getByRole('alert')).toHaveTextContent('Unable to load customer reviews.');
    fireEvent.click(screen.getByRole('button', { name: 'Retry reviews' }));
    expect(onRetry).toHaveBeenCalledTimes(1);
});
