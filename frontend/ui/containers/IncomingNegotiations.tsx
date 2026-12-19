import axios from 'axios';
import { FormEvent, useContext, useEffect, useState } from 'react';
import { Link, Navigate, useParams } from 'react-router-dom';
import {
    Negotiation, NegotiationOffer, NegotiationService, NegotiationStatus, OfferTerms,
} from '../api/negotiationServices';
import UserContext from '../context/userContext';

import '../components/new-task-master/new-task-master.css';
import './IncomingNegotiations.css';

const INBOX = '/negotiations/incoming';
const MAX_OFFERS = 6;

const statusLabels: Record<NegotiationStatus, string> = {
    DRAFT: 'Draft',
    AWAITING_REQUESTER_APPROVAL: 'Awaiting requester approval',
    OFFERED: 'Offered',
    COUNTERED: 'Countered — waiting for requester',
    AGREED: 'Agreed — not yet booked',
    BOOKING_CREATED: 'Booking created',
    DECLINED: 'Declined',
    EXPIRED: 'Expired',
    CANCELLED: 'Cancelled',
};

function formatTime(utc: string) {
    return <time dateTime={utc}>{new Date(utc).toLocaleString(undefined, { timeZoneName: 'short' })}</time>;
}

function rate(offer: NegotiationOffer) {
    return `${offer.currency} ${offer.ratePerHour.toFixed(2)}/hour`;
}

function OfferTermsView({ offer, expiry }: { offer: NegotiationOffer; expiry: string }) {
    return (
        <dl className="negotiation-terms">
            <dt>Slot start</dt><dd>{formatTime(offer.slotStartUtc)}</dd>
            <dt>Duration</dt><dd>{offer.durationHours} {offer.durationHours === 1 ? 'hour' : 'hours'}</dd>
            <dt>Rate</dt><dd>{rate(offer)}</dd>
            <dt>Expires</dt><dd>{formatTime(expiry)}</dd>
            <dt>Message</dt><dd className="negotiation-message">{offer.message || 'No message'}</dd>
        </dl>
    );
}

function NegotiationInbox() {
    const [items, setItems] = useState<Negotiation[] | null>(null);
    const [error, setError] = useState(false);

    useEffect(() => {
        let current = true;
        NegotiationService.list().then(data => {
            if (current) setItems(data);
        }).catch(() => {
            if (current) setError(true);
        });
        return () => { current = false; };
    }, []);

    return (
        <>
            <h1>Negotiation Requests</h1>
            {error && <p role="alert" className="form-feedback error">Unable to load negotiation requests.</p>}
            {!error && !items && <p role="status">Loading negotiation requests…</p>}
            {items?.length === 0 && <p className="empty-state">No incoming negotiations.</p>}
            {items?.map(item => (
                <article className="negotiation-panel" key={item.id}>
                    <h2>TaskMaster profile {item.taskMasterId}</h2>
                    <p>{statusLabels[item.status]}</p>
                    <p>
                        {formatTime(item.currentOffer.slotStartUtc)} · {rate(item.currentOffer)}
                        {' · Expires '}{formatTime(item.expiresAtUtc)}
                    </p>
                    <Link to={`${INBOX}/${encodeURIComponent(item.id)}`}>View negotiation</Link>
                </article>
            ))}
        </>
    );
}

function CounterForm({ negotiation, onSubmit, onCancel, disabled }: {
    negotiation: Negotiation;
    onSubmit: (terms: OfferTerms) => void;
    onCancel: () => void;
    disabled: boolean;
}) {
    const { currentOffer } = negotiation;
    const [error, setError] = useState('');

    function submit(event: FormEvent<HTMLFormElement>) {
        event.preventDefault();
        const values = new FormData(event.currentTarget);
        const slot = new Date(`${values.get('slot')}Z`);
        const expiry = new Date(`${values.get('expiry')}Z`);
        const now = Date.now();
        if (!(slot.getTime() > now) || !(expiry.getTime() > now) || expiry > slot) {
            setError('Use future UTC times, with the expiration no later than the slot start.');
            return;
        }
        setError('');
        onSubmit({
            slotStartUtc: slot.toISOString(),
            durationHours: Number(values.get('duration')),
            ratePerHour: Number(values.get('rate')),
            currency: currentOffer.currency,
            expiresAtUtc: expiry.toISOString(),
            message: String(values.get('message')).trim() || null,
        });
    }

    return (
        <form onSubmit={submit}>
            <fieldset disabled={disabled} className="negotiation-counter-form">
                <legend>Counteroffer</legend>
                <label>
                    Slot start (UTC)
                    <input name="slot" type="datetime-local" step={3600} required
                        defaultValue={currentOffer.slotStartUtc.slice(0, 16)} />
                </label>
                <label>
                    Duration (hours)
                    <input name="duration" type="number" min={1} max={24} step={1} required
                        defaultValue={currentOffer.durationHours} />
                </label>
                <label>
                    Rate ({currentOffer.currency}/hour)
                    <input name="rate" type="number" min={0.01} step={0.01} required
                        defaultValue={currentOffer.ratePerHour} />
                </label>
                <label>
                    Expires (UTC)
                    <input name="expiry" type="datetime-local" required defaultValue={negotiation.expiresAtUtc.slice(0, 16)} />
                </label>
                <label>
                    Message (optional)
                    <textarea name="message" maxLength={1000} rows={3} />
                </label>
                {error && <p role="alert" className="form-feedback error">{error}</p>}
                <div className="negotiation-actions">
                    <button className="ui button" type="button" onClick={onCancel}>Cancel counter</button>
                    <button className="ui primary button" type="submit">Send counteroffer</button>
                </div>
            </fieldset>
        </form>
    );
}

function NegotiationDetail({ id }: { id: string }) {
    const [item, setItem] = useState<Negotiation | null>(null);
    const [loadError, setLoadError] = useState('');
    const [feedback, setFeedback] = useState<{ text: string; error: boolean } | null>(null);
    const [reload, setReload] = useState(0);
    const [pending, setPending] = useState(false);
    const [showCounter, setShowCounter] = useState(false);
    const [serverExpired, setServerExpired] = useState(false);
    const [now, setNow] = useState(Date.now);
    const deadline = item?.status === 'OFFERED' ? Date.parse(item.expiresAtUtc) : undefined;

    useEffect(() => {
        let current = true;
        NegotiationService.get(id).then(data => {
            if (current) setItem(data);
        }).catch((error: unknown) => {
            if (!current) return;
            setLoadError(axios.isAxiosError(error) && error.response?.status === 404
                ? 'This negotiation is not available.'
                : 'Unable to load negotiation details.');
        });
        return () => { current = false; };
    }, [id, reload]);

    useEffect(() => {
        if (deadline === undefined || deadline <= now) return;
        const timer = window.setTimeout(() => setNow(Date.now()),
            Math.min(Math.max(0, deadline - Date.now()), 2_147_483_647));
        return () => window.clearTimeout(timer);
    }, [deadline, now]);

    const actionable = deadline !== undefined && deadline > now && !serverExpired;
    const canCounter = actionable && item.currentOfferVersion < MAX_OFFERS;

    async function respond(action: 'accept' | 'decline' | 'counter', terms?: OfferTerms) {
        if (!item || !actionable || pending || deadline <= Date.now()) return;
        if (action === 'counter' && (!canCounter || !terms)) return;
        const precondition = { expectedOfferVersion: item.currentOfferVersion, expectedStatus: item.status };
        setPending(true);
        setFeedback(null);
        try {
            const updated = action === 'counter'
                ? await NegotiationService.counter(id, precondition, terms)
                : await NegotiationService.respond(id, action, precondition);
            setItem(updated);
            setShowCounter(false);
            setFeedback({ text: action === 'counter' ? 'Counteroffer sent.' : 'Response saved.', error: false });
        } catch (error) {
            const response = axios.isAxiosError<{ code?: string }>(error) ? error.response : undefined;
            if (response?.status === 409 && response.data?.code === 'StaleWrite') {
                setFeedback({ text: 'This offer changed before your response was saved. Review the refreshed terms before responding again.', error: false });
                setShowCounter(false);
                setItem(null);
                setReload(count => count + 1);
            } else if (response?.status === 404) {
                setItem(null);
                setLoadError('This negotiation is not available.');
            } else if (response?.data?.code === 'OfferExpired') {
                setServerExpired(true);
                setFeedback({ text: 'This offer has expired. Your response was not saved.', error: true });
            } else {
                const text = response?.data?.code === 'SlotUnavailable' ? 'That time slot is no longer available.'
                    : response?.data?.code === 'OfferLimitReached' ? 'The offer limit has been reached.'
                    : response?.data?.code === 'ValidationFailed' ? 'Check the proposed terms and try again.'
                    : 'Unable to save your response.';
                setFeedback({ text, error: true });
            }
        } finally {
            setPending(false);
        }
    }

    return (
        <>
            <Link to={INBOX}>Back to negotiation requests</Link>
            <h1>Negotiation Details</h1>
            {loadError && <p role="alert" className="form-feedback error">{loadError}</p>}
            {feedback && <p role={feedback.error ? 'alert' : 'status'}>{feedback.text}</p>}
            {pending && <p role="status">Saving response…</p>}
            {!loadError && !item && <p role="status">Loading negotiation details…</p>}
            {item && (
                <>
                    <section className="negotiation-panel">
                        <h2>Current offer (version {item.currentOfferVersion})</h2>
                        <p>TaskMaster profile {item.taskMasterId}</p>
                        <p><strong>Status:</strong> {statusLabels[item.status]}</p>
                        <OfferTermsView offer={item.currentOffer} expiry={item.expiresAtUtc} />
                        {item.status === 'OFFERED' && !actionable && <p>This offer has expired.</p>}
                        {actionable && !canCounter && <p>No more counteroffers can be sent.</p>}
                        {actionable && !showCounter && (
                            <div className="negotiation-actions">
                                <button className="ui primary button" type="button" disabled={pending}
                                    onClick={() => respond('accept')}>Accept</button>
                                <button className="ui button" type="button" disabled={pending}
                                    onClick={() => respond('decline')}>Decline</button>
                                {canCounter && <button className="ui button" type="button" disabled={pending}
                                    onClick={() => setShowCounter(true)}>Counter</button>}
                            </div>
                        )}
                        {canCounter && showCounter && (
                            <CounterForm negotiation={item} disabled={pending}
                                onCancel={() => setShowCounter(false)} onSubmit={terms => respond('counter', terms)} />
                        )}
                    </section>
                    <section className="negotiation-panel">
                        <h2>Offer history</h2>
                        <ol>
                            {item.offers.map(offer => (
                                <li key={offer.offerId}>
                                    <h3>Version {offer.version} — {offer.proposedBy === 'REQUESTER' ? 'Requester' : 'TaskMaster'}</h3>
                                    <p>Proposed {formatTime(offer.createdAtUtc)}</p>
                                    <OfferTermsView offer={offer} expiry={offer.expiresAtUtc} />
                                </li>
                            ))}
                        </ol>
                    </section>
                </>
            )}
        </>
    );
}

export default function IncomingNegotiations() {
    const { username } = useContext(UserContext);
    const { id } = useParams<{ id: string }>();
    if (!username) return <Navigate to="/signin" replace />;
    return (
        <main className="new-taskmaster-page">
            {id ? <NegotiationDetail key={`${username}:${id}`} id={id} /> : <NegotiationInbox key={username} />}
        </main>
    );
}
