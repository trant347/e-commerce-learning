import '@testing-library/jest-dom';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axios from 'axios';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { Negotiation, NegotiationOffer } from '../api/negotiationServices';
import UserContext from '../context/userContext';
import IncomingNegotiations from './IncomingNegotiations';

const BASE = '/calendar-service/api/taskmasters/me/negotiations';
const PAGE = '/negotiations/incoming';
const offer: NegotiationOffer = {
    offerId: 'original', version: 1, proposedBy: 'REQUESTER',
    slotStartUtc: '2099-07-12T15:00:00Z', durationHours: 2, ratePerHour: 45.50,
    currency: 'USD', message: 'Please bring a ladder.',
    createdAtUtc: '2099-07-10T10:00:00Z', expiresAtUtc: '2099-07-11T19:00:00Z',
};
const offered: Negotiation = {
    id: 'offer-1', taskMasterId: 'tm-1', status: 'OFFERED',
    currentOfferVersion: 1, currentOffer: offer, offers: [offer],
    expiresAtUtc: '2099-07-12T12:00:00Z', createdAtUtc: offer.createdAtUtc,
    updatedAtUtc: offer.createdAtUtc,
};
const originalPreconditions = { expectedOfferVersion: 1, expectedStatus: 'OFFERED' };
const bearer = { headers: { Authorization: 'Bearer test-token' } };

function renderAt(path = `${PAGE}/${offered.id}`, username = 'alice') {
    return render(
        <UserContext.Provider value={{ username, setUsername: jest.fn() }}>
            <MemoryRouter initialEntries={[path]} future={{ v7_startTransition: true, v7_relativeSplatPath: true }}>
                <Routes>
                    <Route path={PAGE} element={<IncomingNegotiations />} />
                    <Route path={`${PAGE}/:id`} element={<IncomingNegotiations />} />
                    <Route path="/signin" element={<h1>Sign in</h1>} />
                </Routes>
            </MemoryRouter>
        </UserContext.Provider>,
    );
}

beforeEach(() => localStorage.setItem('token', 'test-token'));
afterEach(() => {
    localStorage.clear();
    jest.restoreAllMocks();
});

test('opens the separate inbox and displays current and historical expiration independently', async () => {
    const get = jest.spyOn(axios, 'get').mockResolvedValueOnce({ data: [offered] }).mockResolvedValueOnce({ data: offered });
    const user = userEvent.setup();
    renderAt(PAGE);

    await user.click(await screen.findByRole('link', { name: 'View negotiation' }));

    const current = (await screen.findByRole('heading', { name: 'Current offer (version 1)' })).parentElement!;
    const history = screen.getByRole('heading', { name: 'Offer history' }).parentElement!;
    expect(within(current).getByText('USD 45.50/hour')).toBeVisible();
    expect(within(current).getByText('Please bring a ladder.')).toBeVisible();
    expect(current.querySelector(`time[datetime="${offered.expiresAtUtc}"]`)).not.toBeNull();
    expect(history.querySelector(`time[datetime="${offer.expiresAtUtc}"]`)).not.toBeNull();
    expect(get).toHaveBeenNthCalledWith(1, BASE, bearer);
    expect(get).toHaveBeenNthCalledWith(2, `${BASE}/offer-1`, bearer);
});

test('requires a sign-in without requesting a private record', async () => {
    const get = jest.spyOn(axios, 'get');
    renderAt(`${PAGE}/offer-1`, null);

    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeVisible();
    expect(get).not.toHaveBeenCalled();
});

test.each([
    ['Accept', 'accept', 'AGREED', 'Agreed — not yet booked'],
    ['Decline', 'decline', 'DECLINED', 'Declined'],
])('%s submits the last-seen preconditions and waits for the server', async (label, action, status, result) => {
    jest.spyOn(axios, 'get').mockResolvedValue({ data: offered });
    let finish: (response: { data: Negotiation }) => void;
    const post = jest.spyOn(axios, 'post').mockReturnValue(new Promise(resolve => { finish = resolve; }));
    renderAt();

    await userEvent.click(await screen.findByRole('button', { name: label }));

    expect(post).toHaveBeenCalledWith(`${BASE}/offer-1/${action}`, originalPreconditions, bearer);
    expect(screen.getByText('Saving response…')).toBeVisible();
    expect(screen.getByRole('button', { name: label })).toBeDisabled();
    expect(screen.queryByText(result)).not.toBeInTheDocument();

    finish({ data: { ...offered, status: status === 'AGREED' ? 'AGREED' : 'DECLINED' } });
    expect(await screen.findByText(result)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Accept' })).not.toBeInTheDocument();
});

test('sends full counter terms in UTC and renders the appended history without changing the prior offer', async () => {
    const counter: NegotiationOffer = { ...offer, offerId: 'counter', version: 2, proposedBy: 'TASKMASTER', ratePerHour: 58, message: 'I can bring it.' };
    const updated: Negotiation = {
        ...offered, status: 'COUNTERED', currentOfferVersion: 2, currentOffer: counter, offers: [offer, counter],
    };
    jest.spyOn(axios, 'get').mockResolvedValue({ data: offered });
    const post = jest.spyOn(axios, 'post').mockResolvedValue({ data: updated });
    const user = userEvent.setup();
    renderAt();

    await user.click(await screen.findByRole('button', { name: 'Counter' }));
    fireEvent.change(screen.getByLabelText('Rate (USD/hour)'), { target: { value: '58' } });
    await user.type(screen.getByLabelText('Message (optional)'), 'I can bring it.');
    await user.click(screen.getByRole('button', { name: 'Send counteroffer' }));

    expect(post).toHaveBeenCalledWith(`${BASE}/offer-1/counter`, {
        ...originalPreconditions, slotStartUtc: '2099-07-12T15:00:00.000Z', durationHours: 2,
        ratePerHour: 58, currency: 'USD', expiresAtUtc: '2099-07-12T12:00:00.000Z',
        message: 'I can bring it.',
    }, bearer);
    expect(await screen.findByRole('heading', { name: 'Version 2 — TaskMaster' })).toBeVisible();
    expect(screen.getByRole('heading', { name: 'Version 1 — Requester' })).toBeVisible();
    expect(screen.getByText('USD 45.50/hour')).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Accept' })).not.toBeInTheDocument();
});

test('reloads stale terms without retrying and only uses the new version on another decision', async () => {
    const replacement = { ...offer, offerId: 'revised', version: 3, ratePerHour: 67 };
    const revised: Negotiation = { ...offered, currentOfferVersion: 3, currentOffer: replacement, offers: [offer, replacement] };
    const get = jest.spyOn(axios, 'get').mockResolvedValueOnce({ data: offered }).mockResolvedValueOnce({ data: revised });
    const post = jest.spyOn(axios, 'post')
        .mockRejectedValueOnce({ isAxiosError: true, response: { status: 409, data: { code: 'StaleWrite' } } })
        .mockResolvedValueOnce({ data: { ...revised, status: 'AGREED' } });
    renderAt();

    await userEvent.click(await screen.findByRole('button', { name: 'Accept' }));

    const refreshed = (await screen.findByRole('heading', { name: 'Current offer (version 3)' })).parentElement!;
    expect(within(refreshed).getByText('USD 67.00/hour')).toBeVisible();
    expect(screen.getByText(/offer changed before your response was saved/i)).toBeVisible();
    expect(get).toHaveBeenCalledTimes(2);
    expect(post).toHaveBeenCalledTimes(1);

    await userEvent.click(screen.getByRole('button', { name: 'Accept' }));
    await waitFor(() => expect(post).toHaveBeenLastCalledWith(`${BASE}/offer-1/accept`, {
        expectedOfferVersion: 3, expectedStatus: 'OFFERED',
    }, bearer));
});

test('removes stale details when reloading returns the same 404 as a missing item', async () => {
    jest.spyOn(axios, 'get').mockResolvedValueOnce({ data: offered })
        .mockRejectedValueOnce({ isAxiosError: true, response: { status: 404 } });
    const post = jest.spyOn(axios, 'post')
        .mockRejectedValueOnce({ isAxiosError: true, response: { status: 409, data: { code: 'StaleWrite' } } });
    renderAt();

    await userEvent.click(await screen.findByRole('button', { name: 'Accept' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('This negotiation is not available.');
    expect(screen.queryByText('Please bring a ladder.')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Accept' })).not.toBeInTheDocument();
    expect(post).toHaveBeenCalledTimes(1);
});

test('keeps expired offers read-only even when the persisted status is offered', async () => {
    jest.spyOn(axios, 'get').mockResolvedValue({ data: { ...offered, expiresAtUtc: '2000-01-01T00:00:00Z' } });
    renderAt();

    expect(await screen.findByText('This offer has expired.')).toBeVisible();
    expect(screen.queryByRole('button', { name: /accept|decline|counter/i })).not.toBeInTheDocument();
});

test('at the revision cap accept and decline remain available but counter is hidden', async () => {
    jest.spyOn(axios, 'get').mockResolvedValue({ data: { ...offered, currentOfferVersion: 6 } });
    renderAt();

    expect(await screen.findByText('No more counteroffers can be sent.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Accept' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Decline' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Counter' })).not.toBeInTheDocument();
});
