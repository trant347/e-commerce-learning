import { render, screen } from '@testing-library/react';
import '@testing-library/jest-dom';
import { MemoryRouter } from 'react-router-dom';

import ProductPage from './index';

describe('ProductPage category labels', () => {
    test('displays catalog names while preserving canonical category props', () => {
        const jobCategories = ['appliance-repair', 'legacy-category'];

        render(
            <MemoryRouter>
                <ProductPage
                    id="taskmaster-1"
                    name="Alice Smith"
                    hourlyRateUsd={60}
                    jobCategories={jobCategories}
                    categoryDisplayNames={{ 'appliance-repair': 'Appliance Repair' }}
                />
            </MemoryRouter>
        );

        expect(screen.getByText('Appliance Repair')).toBeInTheDocument();
        expect(screen.getByText('legacy-category')).toBeInTheDocument();
        expect(jobCategories).toEqual(['appliance-repair', 'legacy-category']);
    });

    test('customer feedback replaces the legacy profile rating without changing the product props', () => {
        const props = {
            id: 'taskmaster-1',
            name: 'Alice Smith',
            hourlyRateUsd: 60,
            rating: 4.9,
            reviews: {
                data: { items: [], page: 1, pageSize: 10, totalCount: 0, averageRating: null },
                retry: jest.fn(),
                changePage: jest.fn(),
            },
        };
        render(<MemoryRouter><ProductPage {...props} /></MemoryRouter>);
        expect(screen.getByLabelText('Customer review summary')).toHaveTextContent('No reviews yet');
        expect(screen.queryByText('4.9')).not.toBeInTheDocument();
        expect(props.rating).toBe(4.9);
        expect(screen.getByRole('link', { name: /book now/i })).toHaveAttribute('href', '/booking/taskmaster-1');
    });
});
