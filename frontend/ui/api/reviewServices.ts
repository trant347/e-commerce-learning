import axios from 'axios';
import Auth from './authenticationStorage';

export interface BookingReview {
    id: string;
    rating: number;
    comment: string | null;
    createdAt: string;
}

export interface SubmitBookingReviewRequest {
    rating: number;
    comment?: string | null;
}

export interface TaskMasterReviewsResponse {
    items: BookingReview[];
    page: number;
    pageSize: number;
    totalCount: number;
    averageRating: number | null;
}

function authHeader() {
    const token = Auth.getToken();
    return token ? { Authorization: `Bearer ${token}` } : {};
}

export const ReviewService = {
    submit(bookingId: string, request: SubmitBookingReviewRequest): Promise<BookingReview> {
        return axios.post(
            `/calendar-service/api/booking/${encodeURIComponent(bookingId)}/review`,
            request,
            { headers: { ...authHeader(), 'Content-Type': 'application/json' } },
        ).then(res => res.data);
    },

    list(taskMasterId: string, page = 1, pageSize = 10): Promise<TaskMasterReviewsResponse> {
        return axios.get(
            `/calendar-service/api/taskmasters/${encodeURIComponent(taskMasterId)}/reviews`,
            { headers: authHeader(), params: { page, pageSize } },
        ).then(res => res.data);
    },
};
