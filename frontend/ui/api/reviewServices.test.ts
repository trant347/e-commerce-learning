import axios from 'axios';
import { ReviewService } from './reviewServices';

jest.mock('axios', () => ({ get: jest.fn(), post: jest.fn() }));

beforeEach(() => {
    jest.resetAllMocks();
    localStorage.clear();
    localStorage.setItem('token', 'review-token');
});

test('submits only the review payload through the authenticated calendar prefix', async () => {
    const review = { id: 'review-1', rating: 4, comment: null, createdAt: '2030-01-01T00:00:00Z' };
    (axios.post as jest.Mock).mockResolvedValue({ data: review });

    await expect(ReviewService.submit('booking/id', { rating: 4, comment: null })).resolves.toEqual(review);
    expect(axios.post).toHaveBeenCalledWith(
        '/calendar-service/api/booking/booking%2Fid/review',
        { rating: 4, comment: null },
        { headers: { Authorization: 'Bearer review-token', 'Content-Type': 'application/json' } },
    );
});

test('reads the typed review page with bearer authentication and paging parameters', async () => {
    const page = { items: [], page: 2, pageSize: 5, totalCount: 0, averageRating: null };
    (axios.get as jest.Mock).mockResolvedValue({ data: page });

    await expect(ReviewService.list('taskmaster/id', 2, 5)).resolves.toEqual(page);
    expect(axios.get).toHaveBeenCalledWith(
        '/calendar-service/api/taskmasters/taskmaster%2Fid/reviews',
        { headers: { Authorization: 'Bearer review-token' }, params: { page: 2, pageSize: 5 } },
    );
});

test('preserves conflict responses for authorized refresh handling', async () => {
    const conflict = { response: { status: 409 } };
    (axios.post as jest.Mock).mockRejectedValue(conflict);
    await expect(ReviewService.submit('booking-1', { rating: 3 })).rejects.toBe(conflict);
});
