import { randomUUID } from 'node:crypto';
import { expect, test } from '@playwright/test';
import { createUserStorageState } from '../helpers';

test('renders a real assistant reply through the BFF', { tag: '@live-ai' }, async ({ request, browser, baseURL }) => {
  if (!baseURL || !/^http:\/\/127\.0\.0\.1:\d+$/.test(baseURL)) {
    throw new Error('The isolated verifier must supply the loopback frontend URL.');
  }

  let phase = 'frontend-ready';
  const stage = (value: string) => {
    phase = value;
    console.log(`[live-ai] stage=${phase}`);
  };
  const suffix = randomUUID().replace(/-/g, '');
  const username = `aibrowser${suffix.slice(0, 16)}`;
  const password = `Av1!${suffix}`;
  const message = 'In one plain-text sentence, explain what a tape measure is used for.';

  try {
    stage('frontend-ready');
    await expect.poll(async () => {
      try {
        return (await request.get('/api/ai-assistant/config', { timeout: 3000 })).status();
      } catch {
        return 0;
      }
    }, { timeout: 30_000 }).toBe(200);

    stage('register');
    const registration = await request.post('/user/register', {
      timeout: 15_000,
      data: { username, password, email: `${username}@example.com`, firstName: 'Test', lastName: 'User', role: 'user' },
    });
    expect(registration.ok(), `Registration HTTP ${registration.status()}`).toBe(true);

    stage('authenticate');
    const login = await request.post('/user/authenticate', { data: { username, password }, timeout: 15_000 });
    expect(login.ok(), `Authentication HTTP ${login.status()}`).toBe(true);
    const token = (await login.text()).trim();
    expect(token.length > 0).toBe(true);

    stage('load-ui');
    const context = await browser.newContext({ baseURL, storageState: createUserStorageState(baseURL, token, username) });
    try {
      const page = await context.newPage();
      await page.goto('/', { waitUntil: 'domcontentloaded', timeout: 30_000 });
      const input = page.getByPlaceholder('Type your question...');
      await input.fill(message, { timeout: 15_000 });

      stage('submit-chat');
      const [response] = await Promise.all([
        page.waitForResponse(response => response.url() === `${baseURL}/api/ai-assistant/chat` &&
          response.request().method() === 'POST', { timeout: 480_000 }),
        page.getByRole('button', { name: 'Send', exact: true }).click({ timeout: 15_000 }),
      ]);
      stage('validate-response');
      console.log(`[live-ai] chat-http=${response.status()}`);
      expect(response.status()).toBe(200);
      const payload: { answer?: unknown } | null = await response.json();
      if (typeof payload?.answer !== 'string' || !payload.answer.trim()) {
        throw new Error('The chat endpoint did not return a non-empty answer.');
      }

      stage('render-response');
      const reply = page.locator('.chat-message-row.from-assistant .chat-message-bubble').last();
      const normalize = (text: string) => text.replace(/\s+/g, ' ').trim();
      const answer = normalize(payload.answer);
      await expect.poll(async () => await reply.isVisible() && normalize(await reply.innerText()) === answer)
        .toBe(true);
    } finally {
      await context.close();
    }

    stage('passed');
  } catch {
    // Keep browser assertions, local storage, and response bodies out of failure logs.
    throw new Error(`Live assistant smoke failed during ${phase}.`);
  }
});
