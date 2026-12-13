import * as React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom';
import { Link } from 'react-router-dom';

jest.mock('./Home', () => ({
    __esModule: true,
    default: () => <div>Home page</div>,
}));

jest.mock('./Product', () => ({
    __esModule: true,
    default: () => <div>TaskMaster profile</div>,
}));

jest.mock('../context/ApplicationBadgeProvider', () => ({
    __esModule: true,
    default: ({ children }) => <>{children}</>,
}));

jest.mock('../components/page-header', () => ({
    __esModule: true,
    default: function TestHeader() {
        const { setUsername } = React.useContext(UserContext);
        const signIn = (username: string) => {
            Auth.authenticateUser('test-token', username);
            setUsername(username);
        };
        return (
            <>
                <Link to="/">Home</Link>
                <button onClick={() => signIn('alice')}>Log in</button>
                <button onClick={() => setUsername(null)}>Log out</button>
                <button onClick={() => signIn('bob')}>Switch account</button>
            </>
        );
    },
}));

jest.mock('../api/aiAssistantServices', () => ({
    __esModule: true,
    default: { getConfig: jest.fn(), chat: jest.fn() },
}));

import App from './App';
import Auth, { UserNameKey } from '../api/authenticationStorage';
import AiAssistantServices, { ChatResponse } from '../api/aiAssistantServices';
import UserContext from '../context/userContext';

function typeQuestion(question: string) {
    fireEvent.change(screen.getByPlaceholderText('Type your question...'), { target: { value: question } });
}

beforeEach(() => {
    localStorage.clear();
    jest.clearAllMocks();
    jest.mocked(AiAssistantServices.chat).mockReset();
    window.history.replaceState({}, '', '/');
    (AiAssistantServices.getConfig as jest.Mock).mockResolvedValue({ historyMessageLimit: 5 });
});

test.each([false, true])('hides chat until login (stored username: %s)', async (hasStoredUsername) => {
    if (hasStoredUsername) {
        localStorage.setItem(UserNameKey, 'alice');
    }
    render(<App />);
    await screen.findByText('Home page');

    expect(screen.queryByText('AI Assistant')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Chat' })).not.toBeInTheDocument();
    expect(AiAssistantServices.getConfig).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: 'Log in' }));

    expect(await screen.findByText('AI Assistant')).toBeInTheDocument();
    expect(AiAssistantServices.getConfig).toHaveBeenCalledTimes(1);
});

test.each([false, true])('removes chat on logout when minimized is %s', async (minimized) => {
    Auth.authenticateUser('test-token', 'alice');
    render(<App />);
    expect(await screen.findByText('AI Assistant')).toBeInTheDocument();

    if (minimized) {
        fireEvent.click(screen.getByRole('button', { name: 'Minimize chat' }));
        expect(screen.getByRole('button', { name: 'Chat' })).toBeInTheDocument();
    }

    fireEvent.click(screen.getByRole('button', { name: 'Log out' }));

    expect(screen.queryByText('AI Assistant')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Chat' })).not.toBeInTheDocument();
    expect(Auth.isUserAuthenticated()).toBe(false);
});

test('keeps the conversation and pending reply when navigating between home and a TaskMaster profile', async () => {
    const question = 'Who can fix a leak?';
    const answer = 'Try [Taylor](/product/taylor).';
    const followUp = 'What does Taylor charge?';
    let resolveReply: (response: ChatResponse) => void;
    const pendingReply = new Promise<ChatResponse>(resolve => { resolveReply = resolve; });
    const chat = jest.mocked(AiAssistantServices.chat);
    chat.mockResolvedValueOnce({ answer, model: 'test', sources: [], mentions: [] })
        .mockReturnValueOnce(pendingReply);

    Auth.authenticateUser('test-token', 'alice');
    render(<App />);
    await screen.findByText('Home page');

    typeQuestion(question);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    const profileLink = await screen.findByRole('link', { name: 'Taylor' });

    typeQuestion(followUp);
    fireEvent.click(profileLink);
    await screen.findByText('TaskMaster profile');

    expect(screen.getByText(question)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Taylor' })).toBeInTheDocument();
    expect(screen.getByPlaceholderText('Type your question...')).toHaveValue(followUp);
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    expect(chat).toHaveBeenNthCalledWith(2, followUp, [
        { role: 'user', content: question },
        { role: 'assistant', content: answer },
    ]);

    fireEvent.click(screen.getByRole('button', { name: 'Minimize chat' }));
    fireEvent.click(screen.getByRole('link', { name: 'Home' }));
    await screen.findByText('Home page');
    fireEvent.click(screen.getByRole('button', { name: 'Chat' }));
    expect(screen.getByText('Thinking...')).toBeInTheDocument();

    resolveReply({ answer: 'Taylor charges $50 an hour.', model: 'test', sources: [], mentions: [] });
    expect(await screen.findByText('Taylor charges $50 an hour.')).toBeInTheDocument();
    expect(screen.getByText(followUp)).toBeInTheDocument();
    expect(screen.getByText(question)).toBeInTheDocument();
    expect(AiAssistantServices.getConfig).toHaveBeenCalledTimes(1);
});

test.each([
    ['signing out and back in', ['Log out', 'Log in']],
    ['switching accounts', ['Switch account']],
])('starts a fresh conversation after %s', async (_action, buttons) => {
    const chat = jest.mocked(AiAssistantServices.chat);
    chat.mockResolvedValueOnce({ answer: 'Your booking is confirmed.', model: 'test', sources: [], mentions: [] })
        .mockResolvedValueOnce({ answer: 'How can I help?', model: 'test', sources: [], mentions: [] });

    Auth.authenticateUser('test-token', 'alice');
    render(<App />);
    await screen.findByText('Home page');
    typeQuestion('Check my booking.');
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    await screen.findByText('Your booking is confirmed.');

    for (const button of buttons) {
        fireEvent.click(screen.getByRole('button', { name: button }));
    }

    expect(screen.queryByText('Check my booking.')).not.toBeInTheDocument();
    expect(screen.queryByText('Your booking is confirmed.')).not.toBeInTheDocument();
    typeQuestion('Can you help me?');
    fireEvent.click(screen.getByRole('button', { name: 'Send' }));
    expect(chat).toHaveBeenNthCalledWith(2, 'Can you help me?', []);
    await screen.findByText('How can I help?');
});
