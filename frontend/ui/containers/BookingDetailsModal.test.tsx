import * as React from 'react';
import '@testing-library/jest-dom';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { Booking, BookingService, openAuthenticatedFile } from '../api/bookingServices';
import { ReviewService } from '../api/reviewServices';
import UserContext from '../context/userContext';
import { BookingDetailsModal } from './MyCalendar';

jest.mock('../api/bookingServices', () => ({
    BookingService: { get: jest.fn(), startWork: jest.fn() },
    openAuthenticatedFile: jest.fn(),
}));
jest.mock('../api/reviewServices', () => ({ ReviewService: { submit: jest.fn() } }));

const savedReview = {
    id: 'review-1',
    rating: 5,
    comment: '<b>Careful work</b>',
    createdAt: '2030-01-16T12:00:00Z',
};

function booking(overrides: Partial<Booking> = {}): Booking {
    return {
        id: 'booking-1',
        taskMasterId: 'taskmaster-1',
        taskMasterUsername: 'worker',
        requesterUsername: 'requester',
        slotStart: '2030-01-15T12:00:00Z',
        durationHours: 1,
        status: 'COMPLETED',
        escrowStatus: 'RELEASED',
        proofFileUrl: '/products/proof.png',
        createdAt: '2030-01-01T12:00:00Z',
        ...overrides,
    };
}

function show(
    value = booking(),
    username = 'requester',
    viewer: 'requester' | 'taskMaster' = 'requester',
) {
    const onUpdated = jest.fn();
    const onClose = jest.fn();
    const element = (next: Booking, nextUsername = username) => (
        <MemoryRouter>
            <UserContext.Provider value={{ username: nextUsername, setUsername: jest.fn() }}>
                <BookingDetailsModal booking={next} viewer={viewer} onUpdated={onUpdated} onClose={onClose} />
            </UserContext.Provider>
        </MemoryRouter>
    );
    const result = render(element(value));
    return { ...result, onUpdated, onClose, reload: (next: Booking, nextUsername?: string) => result.rerender(element(next, nextUsername)) };
}

function choose(rating: number) {
    fireEvent.click(screen.getByRole('radio', { name: `${rating} ${rating === 1 ? 'star' : 'stars'}` }));
}

function submit() {
    fireEvent.click(screen.getByRole('button', { name: 'Submit review' }));
}

beforeEach(() => {
    jest.resetAllMocks();
    (ReviewService.submit as jest.Mock).mockResolvedValue(savedReview);
});

test('the footer contains one styled Submit action and the header closes without submitting', () => {
    const { onClose } = show();
    const submitButton = screen.getByRole('button', { name: 'Submit review' });
    expect(submitButton).toHaveTextContent(/^Submit$/);
    expect(submitButton).toHaveAttribute('type', 'submit');
    expect(submitButton.closest('form')).toBeNull();
    expect(document.getElementById(submitButton.getAttribute('form'))).toContainElement(screen.getByRole('textbox'));
    expect(screen.getAllByRole('button')).toHaveLength(2);
    const closeButton = screen.getByRole('button', { name: 'Close dialog' });
    expect(closeButton.parentElement).toContainElement(screen.getByRole('heading', { name: 'Booking details' }));
    fireEvent.click(closeButton);
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(ReviewService.submit).not.toHaveBeenCalled();
});

test.each([1, 5])('%i stars requires a non-blank comment', rating => {
    show();
    choose(rating);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: ' \n ' } });
    submit();
    expect(screen.getByRole('textbox')).toBeRequired();
    expect(screen.getByRole('alert')).toHaveTextContent('A comment is required');
    expect(ReviewService.submit).not.toHaveBeenCalled();
});

test.each([2, 3, 4])('%i stars accepts an optional blank comment', async rating => {
    show();
    choose(rating);
    expect(screen.getByRole('textbox')).not.toBeRequired();
    submit();
    await screen.findByRole('region', { name: 'Saved review' });
    expect(ReviewService.submit).toHaveBeenCalledWith('booking-1', { rating, comment: null });
});

test('rating changes preserve input and immediately update required-comment validation', () => {
    show();
    choose(3);
    const comment = screen.getByRole('textbox');
    fireEvent.change(comment, { target: { value: 'Keep this comment' } });
    choose(5);
    expect(comment).toHaveValue('Keep this comment');
    fireEvent.change(comment, { target: { value: '' } });
    expect(screen.getByRole('alert')).toHaveTextContent('A comment is required');
    choose(2);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(comment).not.toBeRequired();
});

test('requires a rating before sending a review', () => {
    show();
    submit();
    expect(screen.getByRole('alert')).toHaveTextContent('Choose a rating');
    expect(ReviewService.submit).not.toHaveBeenCalled();
});

test('radio stars support keyboard selection', async () => {
    show();
    const user = userEvent.setup();
    screen.getByRole('radio', { name: '2 stars' }).focus();
    await user.keyboard('[ArrowRight]');
    expect(screen.getByRole('radio', { name: '3 stars' })).toBeChecked();
});

test('rejects more than 2,000 normalized UTF-16 units without truncating input', async () => {
    show();
    choose(4);
    const value = '\uD83D\uDE00'.repeat(1000) + 'x';
    fireEvent.change(screen.getByRole('textbox'), { target: { value } });
    submit();
    expect(screen.getByRole('alert')).toHaveTextContent('no more than 2,000');
    expect(screen.getByRole('textbox')).toHaveValue(value);
    expect(ReviewService.submit).not.toHaveBeenCalled();
    fireEvent.change(screen.getByRole('textbox'), { target: { value: `  ${value.slice(0, -1)} \n` } });
    submit();
    await screen.findByRole('region', { name: 'Saved review' });
    expect(ReviewService.submit).toHaveBeenCalledWith('booking-1', { rating: 4, comment: value.slice(0, -1) });
});

test.each([
    ['worker', {}],
    ['admin', {}],
    ['unrelated', {}],
    [null, {}],
    ['requester', { status: 'IMPLEMENTED' }],
    ['requester', { status: 'ACCEPTED' }],
    ['requester', { proofFileUrl: undefined }],
    ['requester', { proofFileUrl: ' \n ' }],
])('hides the form for ineligible or unauthorized viewers (%s, %j)', (username, overrides) => {
    show(booking(overrides as Partial<Booking>), username);
    expect(screen.queryByRole('button', { name: 'Submit review' })).not.toBeInTheDocument();
});

test('checks normalized actual identity, not the viewer presentation prop', () => {
    show(booking(), ' Requester ', 'taskMaster');
    expect(screen.getByRole('button', { name: 'Submit review' })).toBeInTheDocument();
});

test('saving disables repeat submissions and updates local and parent state without payment changes', async () => {
    let resolve: (value: typeof savedReview) => void;
    (ReviewService.submit as jest.Mock).mockReturnValue(new Promise(done => { resolve = done; }));
    const original = booking();
    const { onUpdated } = show(original);
    choose(5);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: '  Careful work  ' } });
    submit();
    expect(screen.getByRole('button', { name: 'Saving review...' })).toBeDisabled();
    expect(screen.getByRole('textbox')).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Saving review...' }));
    expect(ReviewService.submit).toHaveBeenCalledTimes(1);
    await act(async () => resolve(savedReview));
    expect(onUpdated).toHaveBeenCalledWith({ ...original, review: savedReview });
    expect(screen.getByRole('region', { name: 'Saved review' })).toBeInTheDocument();
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
    expect(BookingService.startWork).not.toHaveBeenCalled();
});

test.each(['requester', 'worker'])('reloaded saved reviews are read-only plain text for %s', username => {
    show(booking({ review: savedReview }), username);
    expect(screen.getByRole('region', { name: 'Saved review' })).toHaveTextContent('<b>Careful work</b>');
    expect(screen.getByLabelText('5 out of 5 stars')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Submit review' })).not.toBeInTheDocument();
    expect(screen.queryByText('Careful work', { selector: 'b' })).not.toBeInTheDocument();
});

test('reopening after completion enables legacy unreviewed bookings, and a saved-review reload removes the form', () => {
    const { reload } = show(booking({ status: 'IMPLEMENTED', review: null }));
    expect(screen.queryByRole('button', { name: 'Submit review' })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('link', { name: /View proof/ }));
    expect(openAuthenticatedFile).toHaveBeenCalledWith('/products/proof.png');
    reload(booking({ review: null }));
    expect(screen.getByRole('button', { name: 'Submit review' })).toBeInTheDocument();
    reload(booking({ review: savedReview }));
    expect(screen.getByRole('region', { name: 'Saved review' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Submit review' })).not.toBeInTheDocument();
});

test.each([
    [new Error('network failure'), 'Unable to save your review'],
    [{ response: { status: 400, data: { errors: { comment: ['Server comment validation failed.'] } } } }, 'Server comment validation failed.'],
])('failed submission preserves input and allows retry', async (error, message) => {
    (ReviewService.submit as jest.Mock).mockRejectedValueOnce(error).mockResolvedValueOnce(savedReview);
    show();
    choose(5);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'My original comment' } });
    submit();
    expect(await screen.findByRole('alert')).toHaveTextContent(message);
    expect(screen.getByRole('textbox')).toHaveValue('My original comment');
    expect(screen.getByRole('radio', { name: '5 stars' })).toBeChecked();
    submit();
    await screen.findByRole('region', { name: 'Saved review' });
    expect(ReviewService.submit).toHaveBeenCalledTimes(2);
});

test('a conflict refreshes the authorized booking and displays the winning review without overwriting it', async () => {
    (ReviewService.submit as jest.Mock).mockRejectedValue({ response: { status: 409 } });
    const refreshed = booking({ review: savedReview });
    (BookingService.get as jest.Mock).mockResolvedValue(refreshed);
    const { onUpdated } = show();
    choose(3);
    submit();
    await screen.findByRole('region', { name: 'Saved review' });
    expect(BookingService.get).toHaveBeenCalledWith('booking-1');
    expect(onUpdated).toHaveBeenCalledWith(refreshed);
    expect(ReviewService.submit).toHaveBeenCalledTimes(1);
});

test('failed conflict refresh preserves input for a safe retry', async () => {
    (ReviewService.submit as jest.Mock).mockRejectedValue({ response: { status: 409 } });
    (BookingService.get as jest.Mock).mockRejectedValueOnce(new Error('network failure')).mockResolvedValueOnce(booking({ review: savedReview }));
    show();
    choose(4);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'Keep my input' } });
    submit();
    expect(await screen.findByRole('alert')).toHaveTextContent('Unable to refresh');
    expect(screen.getByRole('textbox')).toHaveValue('Keep my input');
    submit();
    await screen.findByRole('region', { name: 'Saved review' });
});

test('conflict refresh honors changed eligibility and proof without creating a review', async () => {
    (ReviewService.submit as jest.Mock).mockRejectedValue({ response: { status: 409 } });
    (BookingService.get as jest.Mock).mockResolvedValue(booking({ proofFileUrl: undefined }));
    const { onUpdated } = show();
    choose(3);
    submit();
    await waitFor(() => expect(onUpdated).toHaveBeenCalled());
    expect(screen.queryByRole('button', { name: 'Submit review' })).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /View proof/ })).not.toBeInTheDocument();
});

test('late responses cannot attach an old review to a different booking', async () => {
    let resolve: (value: typeof savedReview) => void;
    (ReviewService.submit as jest.Mock).mockReturnValue(new Promise(done => { resolve = done; }));
    const { reload, onUpdated } = show();
    choose(3);
    submit();
    reload(booking({ id: 'booking-2' }));
    await act(async () => resolve(savedReview));
    expect(onUpdated).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Submit review' })).toBeInTheDocument();
});

test('closing during submission does not update an unmounted booking', async () => {
    let resolve: (value: typeof savedReview) => void;
    (ReviewService.submit as jest.Mock).mockReturnValue(new Promise(done => { resolve = done; }));
    const { unmount, onUpdated } = show();
    choose(3);
    submit();
    unmount();
    await act(async () => resolve(savedReview));
    expect(onUpdated).not.toHaveBeenCalled();
});

test('proof and closing remain independent of skipped or failed reviews', async () => {
    (ReviewService.submit as jest.Mock).mockRejectedValue(new Error('offline'));
    const { onClose, onUpdated } = show();
    fireEvent.click(screen.getByRole('link', { name: /View proof of job/ }));
    expect(openAuthenticatedFile).toHaveBeenCalledWith('/products/proof.png');
    choose(3);
    submit();
    await screen.findByRole('alert');
    fireEvent.click(screen.getByRole('link', { name: /View proof of job/ }));
    fireEvent.click(screen.getByRole('button', { name: 'Close dialog' }));
    expect(openAuthenticatedFile).toHaveBeenCalledTimes(2);
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(onUpdated).not.toHaveBeenCalled();
    expect(BookingService.startWork).not.toHaveBeenCalled();
});

test('closing without a review leaves proof and completion untouched', () => {
    const { onClose, onUpdated } = show();
    fireEvent.click(screen.getByRole('button', { name: 'Close dialog' }));
    expect(onClose).toHaveBeenCalled();
    expect(onUpdated).not.toHaveBeenCalled();
    expect(ReviewService.submit).not.toHaveBeenCalled();
    expect(screen.getByText('COMPLETED')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /View proof/ })).toBeInTheDocument();
});
