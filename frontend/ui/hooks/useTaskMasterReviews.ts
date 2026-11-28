import * as React from 'react';
import { ReviewService, TaskMasterReviewsResponse } from '../api/reviewServices';

export function useTaskMasterReviews(taskMasterId?: string) {
    const [selection, setSelection] = React.useState({ taskMasterId, page: 1 });
    const [attempt, setAttempt] = React.useState(0);
    const [result, setResult] = React.useState<{
        taskMasterId: string;
        page: number;
        data?: TaskMasterReviewsResponse;
        error?: string;
    } | null>(null);
    const page = selection.taskMasterId === taskMasterId ? selection.page : 1;

    React.useEffect(() => {
        if (!taskMasterId) return;
        let active = true;
        setResult(null);
        ReviewService.list(taskMasterId, page, 10)
            .then(data => {
                if (active) setResult({ taskMasterId, page, data });
            })
            .catch(() => {
                if (active) setResult({ taskMasterId, page, error: 'Unable to load customer reviews.' });
            });
        return () => { active = false; };
    }, [taskMasterId, page, attempt]);

    const current = result?.taskMasterId === taskMasterId && result?.page === page ? result : null;
    return {
        data: current?.data,
        error: current?.error,
        loading: !!taskMasterId && !current,
        page,
        retry: () => setAttempt(value => value + 1),
        changePage: (nextPage: number) => {
            if (Number.isInteger(nextPage) && nextPage >= 1 && nextPage <= 1000) {
                setSelection({ taskMasterId, page: nextPage });
            }
        },
    };
}
