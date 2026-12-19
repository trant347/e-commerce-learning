import axios from 'axios';
import Auth from './authenticationStorage';

export type NegotiationStatus =
    | 'DRAFT' | 'AWAITING_REQUESTER_APPROVAL' | 'OFFERED' | 'COUNTERED' | 'AGREED'
    | 'BOOKING_CREATED' | 'DECLINED' | 'EXPIRED' | 'CANCELLED';

export interface OfferTerms {
    slotStartUtc: string;
    durationHours: number;
    ratePerHour: number;
    currency: string;
    expiresAtUtc: string;
    message: string | null;
}

export interface NegotiationOffer extends OfferTerms {
    offerId: string;
    version: number;
    proposedBy: 'REQUESTER' | 'TASKMASTER';
    createdAtUtc: string;
}

export interface Negotiation {
    id: string;
    taskMasterId: string;
    status: NegotiationStatus;
    currentOfferVersion: number;
    currentOffer: NegotiationOffer;
    expiresAtUtc: string;
    createdAtUtc: string;
    updatedAtUtc: string;
    offers: NegotiationOffer[];
}

interface NegotiationPrecondition {
    expectedOfferVersion: number;
    expectedStatus: NegotiationStatus;
}

const BASE = '/calendar-service/api/taskmasters/me/negotiations';

function headers() {
    const token = Auth.getToken();
    return token ? { Authorization: `Bearer ${token}` } : {};
}

function itemPath(id: string) {
    return `${BASE}/${encodeURIComponent(id)}`;
}

export const NegotiationService = {
    list(): Promise<Negotiation[]> {
        return axios.get<Negotiation[]>(BASE, { headers: headers() }).then(response => response.data);
    },
    get(id: string): Promise<Negotiation> {
        return axios.get<Negotiation>(itemPath(id), { headers: headers() }).then(response => response.data);
    },
    respond(id: string, action: 'accept' | 'decline', precondition: NegotiationPrecondition): Promise<Negotiation> {
        return axios.post<Negotiation>(`${itemPath(id)}/${action}`, precondition, { headers: headers() })
            .then(response => response.data);
    },
    counter(id: string, precondition: NegotiationPrecondition, terms: OfferTerms): Promise<Negotiation> {
        return axios.post<Negotiation>(`${itemPath(id)}/counter`, { ...terms, ...precondition }, { headers: headers() })
            .then(response => response.data);
    },
};
