import * as React from 'react';
import { useParams } from 'react-router-dom';
import ProductPage from "../components/product-page";
import {TaskMasterServices} from "../api/taskMasterServices";
import { useCategoryCatalog } from '../hooks/useCategoryCatalog';
import { TaskMaster } from '../common/interfaces';
import { useTaskMasterReviews } from '../hooks/useTaskMasterReviews';

const errorMessageStyle: React.CSSProperties = {
    display: "flex",
    paddingTop: "20px",
    justifyContent: "center"
};

export default function Product() {
    const { id } = useParams<{ id: string }>();
    const { displayNamesById } = useCategoryCatalog();
    const reviews = useTaskMasterReviews(id);
    const [profile, setProfile] = React.useState<{
        id: string;
        taskMaster?: TaskMaster;
        error?: string;
    } | null>(null);

    React.useEffect(() => {
        if (!id) return;
        let active = true;
        setProfile(null);
        TaskMasterServices.getTaskMasterById(id)
            .then(taskMaster => {
                if (active) setProfile({ id, taskMaster });
            })
            .catch(() => {
                if (active) setProfile({ id, error: "You need to log in to view the content" });
            });
        return () => { active = false; };
    }, [id]);

    const current = profile?.id === id ? profile : null;
    if (current?.error) {
        return <div style={errorMessageStyle}>{current.error}</div>;
    }

    if (!current?.taskMaster) {
        return <></>;
    }

    return <ProductPage
        {...current.taskMaster}
        categoryDisplayNames={displayNamesById}
        reviews={reviews}
    />;
}
