import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import '@testing-library/jest-dom';
import { Link, MemoryRouter, Route, Routes } from 'react-router-dom';

jest.mock('../api/taskMasterServices', () => ({
    TaskMasterServices: {
        getTaskMasterById: jest.fn(),
        listCategoryMetadata: jest.fn(),
    },
}));
jest.mock('../api/reviewServices', () => ({ ReviewService: { list: jest.fn() } }));

import { TaskMasterServices } from '../api/taskMasterServices';
import { ReviewService, TaskMasterReviewsResponse } from '../api/reviewServices';
import Product from './Product';

const getTaskMasterByIdMock = TaskMasterServices.getTaskMasterById as jest.Mock;
const listCategoryMetadataMock = TaskMasterServices.listCategoryMetadata as jest.Mock;
const listReviewsMock = ReviewService.list as jest.Mock;

function profile(id = 'taskmaster-1') {
    return {
        id,
        name: id === 'taskmaster-1' ? 'Alice Smith' : 'Bob Smith',
        age: 35,
        location: 'Boston, MA',
        rating: 4.9,
        jobCategories: ['carpentry'],
        hourlyRateUsd: 60,
    };
}

function reviewPage(comment: string, page = 1): TaskMasterReviewsResponse {
    return {
        items: [{ id: `${comment}-id`, rating: 3, comment, createdAt: '2030-01-01T12:00:00Z' }],
        page,
        pageSize: 10,
        totalCount: 11,
        averageRating: 3.5,
    };
}

function renderProfile() {
    return render(
        <MemoryRouter initialEntries={['/product/taskmaster-1']}>
            <Link to="/product/taskmaster-2">Other profile</Link>
            <Routes>
                <Route path="/product/:id" element={<Product />} />
            </Routes>
        </MemoryRouter>,
    );
}

describe('Product profile loading', () => {
    beforeEach(() => {
        getTaskMasterByIdMock.mockReset();
        listCategoryMetadataMock.mockReset();
        listReviewsMock.mockReset();
        listReviewsMock.mockResolvedValue({ items: [], page: 1, pageSize: 10, totalCount: 0, averageRating: null });
        listCategoryMetadataMock.mockResolvedValue([
            {
                id: 'carpentry',
                displayName: 'Carpentry',
                description: 'Wood construction and repair.',
            },
        ]);
    });

    test('does not render booking controls until the profile has loaded', async () => {
        let resolveTaskMaster: (value: {
            id: string;
            name: string;
            age: number;
            location: string;
            rating: number;
            jobCategories: string[];
            hourlyRateUsd: number;
        }) => void = () => {};
        const taskMasterRequest = new Promise<{
            id: string;
            name: string;
            age: number;
            location: string;
            rating: number;
            jobCategories: string[];
            hourlyRateUsd: number;
        }>(resolve => {
            resolveTaskMaster = resolve;
        });
        getTaskMasterByIdMock.mockReturnValue(taskMasterRequest);

        render(
            <MemoryRouter initialEntries={['/product/taskmaster-1']}>
                <Routes>
                    <Route path="/product/:id" element={<Product />} />
                </Routes>
            </MemoryRouter>
        );

        expect(screen.queryByRole('link', { name: /book now/i })).not.toBeInTheDocument();

        await act(async () => {
            resolveTaskMaster({
                id: 'taskmaster-1',
                name: 'Alice Smith',
                age: 35,
                location: 'Boston, MA',
                rating: 5,
                jobCategories: ['carpentry'],
                hourlyRateUsd: 60,
            });
            await taskMasterRequest;
        });

        expect(await screen.findByRole('link', { name: /book now/i }))
            .toHaveAttribute('href', '/booking/taskmaster-1');
    });

    test('a slow review request does not block profile content or booking controls', async () => {
        getTaskMasterByIdMock.mockResolvedValue(profile());
        listReviewsMock.mockReturnValue(new Promise(() => {}));
        renderProfile();
        expect(await screen.findByRole('heading', { name: 'Alice Smith' })).toBeInTheDocument();
        expect(screen.getByRole('link', { name: /book now/i })).toHaveAttribute('href', '/booking/taskmaster-1');
        expect(screen.getByRole('status')).toHaveTextContent('Loading customer reviews');
        expect(screen.queryByText('4.9')).not.toBeInTheDocument();
    });

    test('review errors are retryable while booking actions remain available', async () => {
        getTaskMasterByIdMock.mockResolvedValue(profile());
        listReviewsMock.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce(reviewPage('Recovered review'));
        renderProfile();
        expect(await screen.findByRole('alert')).toHaveTextContent('Unable to load customer reviews');
        expect(screen.getByRole('link', { name: /book now/i })).toHaveAttribute('href', '/booking/taskmaster-1');
        expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('Unavailable');
        fireEvent.click(screen.getByRole('button', { name: 'Retry reviews' }));
        expect(await screen.findByText('Recovered review')).toBeInTheDocument();
        expect(listReviewsMock).toHaveBeenNthCalledWith(2, 'taskmaster-1', 1, 10);
        expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('3.5 out of 5 (11 reviews)');
    });

    test('profile pagination loads separate review pages without refetching product data', async () => {
        getTaskMasterByIdMock.mockResolvedValue(profile());
        listReviewsMock.mockResolvedValueOnce(reviewPage('First page')).mockResolvedValueOnce(reviewPage('Second page', 2));
        renderProfile();
        await screen.findByText('First page');
        fireEvent.click(screen.getByRole('button', { name: 'Next reviews' }));
        expect(await screen.findByText('Second page')).toBeInTheDocument();
        expect(screen.queryByText('First page')).not.toBeInTheDocument();
        expect(listReviewsMock).toHaveBeenNthCalledWith(2, 'taskmaster-1', 2, 10);
        expect(getTaskMasterByIdMock).toHaveBeenCalledTimes(1);
        expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('3.5 out of 5 (11 reviews)');
    });

    test.each(['success', 'failure'])('late review %s cannot affect another TaskMaster profile', async outcome => {
        let resolve: (value: TaskMasterReviewsResponse) => void;
        let reject: (reason: Error) => void;
        listReviewsMock.mockReturnValueOnce(new Promise((done, fail) => { resolve = done; reject = fail; }))
            .mockResolvedValueOnce(reviewPage('Bob review'));
        getTaskMasterByIdMock.mockImplementation(id => Promise.resolve(profile(id)));
        renderProfile();
        await screen.findByRole('heading', { name: 'Alice Smith' });
        fireEvent.click(screen.getByRole('link', { name: 'Other profile' }));
        await screen.findByText('Bob review');
        await act(async () => {
            if (outcome === 'success') resolve(reviewPage('Stale Alice review'));
            else reject(new Error('late failure'));
        });
        expect(screen.getByText('Bob review')).toBeInTheDocument();
        expect(screen.queryByText('Stale Alice review')).not.toBeInTheDocument();
        expect(screen.queryByRole('alert')).not.toBeInTheDocument();
        expect(screen.getByRole('link', { name: /book now/i })).toHaveAttribute('href', '/booking/taskmaster-2');
    });

    test('switching profiles resets review paging and clears the previous reviews immediately', async () => {
        getTaskMasterByIdMock.mockImplementation(id => Promise.resolve(profile(id)));
        let resolve: (value: TaskMasterReviewsResponse) => void;
        listReviewsMock.mockResolvedValueOnce(reviewPage('Alice first page'))
            .mockResolvedValueOnce(reviewPage('Alice second page', 2))
            .mockReturnValueOnce(new Promise(done => { resolve = done; }));
        renderProfile();
        await screen.findByText('Alice first page');
        fireEvent.click(screen.getByRole('button', { name: 'Next reviews' }));
        await screen.findByText('Alice second page');
        fireEvent.click(screen.getByRole('link', { name: 'Other profile' }));
        expect(screen.queryByText('Alice second page')).not.toBeInTheDocument();
        await waitFor(() => expect(listReviewsMock).toHaveBeenNthCalledWith(3, 'taskmaster-2', 1, 10));
        await act(async () => resolve(reviewPage('Bob first page')));
        expect(screen.getByText('Bob first page')).toBeInTheDocument();
    });

    test('a late profile response cannot show the wrong identity or booking link alongside current reviews', async () => {
        let resolve: (value: ReturnType<typeof profile>) => void;
        getTaskMasterByIdMock.mockReturnValueOnce(new Promise(done => { resolve = done; }))
            .mockResolvedValueOnce(profile('taskmaster-2'));
        listReviewsMock.mockResolvedValueOnce(reviewPage('Alice review')).mockResolvedValueOnce(reviewPage('Bob review'));
        renderProfile();
        fireEvent.click(screen.getByRole('link', { name: 'Other profile' }));
        await screen.findByRole('heading', { name: 'Bob Smith' });
        await act(async () => resolve(profile()));
        expect(screen.queryByRole('heading', { name: 'Alice Smith' })).not.toBeInTheDocument();
        expect(screen.getByRole('link', { name: /book now/i })).toHaveAttribute('href', '/booking/taskmaster-2');
        expect(screen.getByText('Bob review')).toBeInTheDocument();
    });
});
