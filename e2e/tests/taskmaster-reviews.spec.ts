import { test, expect, APIRequestContext, Browser, Page, request } from '@playwright/test';
import * as fs from 'fs';
import * as path from 'path';
import { ADMIN, FRONTEND_URL } from '../config';
import { deleteUserAsAdmin, loginAndGetToken, registerUser, writeStorageState } from '../helpers';

interface BookingReview {
  id: string;
  rating: number;
  comment: string | null;
  createdAt: string;
}

interface Booking {
  id: string;
  status: string;
  escrowStatus?: string;
  latestPaymentStatus?: string;
  review?: BookingReview | null;
}

interface TaskMasterReviewsResponse {
  items: BookingReview[];
  page: number;
  pageSize: number;
  totalCount: number;
  averageRating: number | null;
}

const proof = {
  name: 'review-proof.png',
  mimeType: 'image/png',
  buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aS1sAAAAASUVORK5CYII=', 'base64'),
};
const bookingBase = '/calendar-service/api/booking';
const publicReviewKeys = ['comment', 'createdAt', 'id', 'rating'];

test.describe.serial('Optional TaskMaster booking reviews through the real stack', () => {
  test.setTimeout(180_000);
  const runId = Date.now().toString(36).toLowerCase();
  const requester = {
    username: `e2e_review_requester_${runId}`,
    password: 'Test1234!',
    email: `e2e_review_requester_${runId}@example.com`,
  };
  const owner = {
    username: `e2e_review_owner_${runId}`,
    password: 'Test1234!',
    email: `e2e_review_owner_${runId}@example.com`,
  };
  const outsider = {
    username: `e2e_review_outsider_${runId}`,
    password: 'Test1234!',
    email: `e2e_review_outsider_${runId}@example.com`,
  };
  const requesterState = path.join('.auth', `review-requester-${runId}.json`);
  const ownerState = path.join('.auth', `review-owner-${runId}.json`);
  let requesterApi: APIRequestContext;
  let ownerApi: APIRequestContext;
  let outsiderApi: APIRequestContext;
  let adminApi: APIRequestContext;
  let anonymousApi: APIRequestContext;
  let adminToken: string;
  let taskMaster: { id: string; name: string };
  let otherTaskMaster: { id: string; name: string };
  let firstReview: BookingReview;
  let firstBooking: Booking;
  let secondReview: BookingReview;

  async function getBooking(id: string): Promise<Booking> {
    const response = await requesterApi.get(`${bookingBase}/${id}`);
    expect(response.status()).toBe(200);
    return response.json();
  }

  async function readReviews(id = taskMaster.id, page = 1, pageSize = 10): Promise<TaskMasterReviewsResponse> {
    const response = await requesterApi.get(`/calendar-service/api/taskmasters/${id}/reviews`, {
      params: { page, pageSize },
    });
    expect(response.status()).toBe(200);
    return response.json();
  }

  async function walletBalances() {
    const balances: number[] = [];
    for (const [api, username] of [[requesterApi, requester.username], [ownerApi, owner.username]] as const) {
      const response = await api.get(`/payment-service/api/wallet/${username}`);
      expect(response.status()).toBe(200);
      balances.push((await response.json()).balance);
    }
    return balances;
  }

  async function openProof(page: Page) {
    const proofResponse = page.waitForResponse(response =>
      response.url().includes('/products/image/') && response.request().method() === 'GET',
    );
    const popupPromise = page.waitForEvent('popup');
    await page.getByRole('link', { name: /View proof of job/ }).click();
    const response = await proofResponse;
    expect(response.status()).toBe(200);
    expect(!!response.request().headers().authorization?.startsWith('Bearer ')).toBe(true);
    const popup = await popupPromise;
    await expect(popup).toHaveURL(/^blob:/);
    await popup.close();
  }

  async function completeBooking(browser: Browser, slotOffset: number) {
    const slot = new Date();
    slot.setUTCDate(slot.getUTCDate() + 10);
    slot.setUTCHours(10 + slotOffset, 0, 0, 0);
    const created = await requesterApi.post(bookingBase, {
      data: {
        taskMasterId: taskMaster.id,
        slotStart: slot.toISOString(),
        durationHours: 1,
        offeredRatePerHour: 50,
        message: 'Real-stack optional review verification.',
      },
    });
    expect(created.status()).toBe(200);
    const id = (await created.json()).id as string;
    const accepted = await ownerApi.post(`${bookingBase}/${id}/accept`, { data: {} });
    expect(accepted.status()).toBe(200);
    const paymentMethod = await requesterApi.post('/payment-service/api/payment/tokenize', {
      data: { cardNumber: '4242424242424242', expiryDate: '12/39', cvv: '123', ownerName: 'E2E Review Requester' },
    });
    expect(paymentMethod.ok()).toBe(true);
    const funding = await requesterApi.post(`${bookingBase}/${id}/pay`, {
      data: { paymentMethodToken: (await paymentMethod.json()).paymentMethodToken },
    });
    expect(funding.status()).toBe(202);
    expect((await funding.json()).status).toBe('PENDING');
    await expect.poll(async () => (await getBooking(id)).escrowStatus, {
      timeout: 60_000, intervals: [500, 1000, 2000],
    }).toBe('FUNDED');
    expect((await ownerApi.post(`${bookingBase}/${id}/start-work`)).status()).toBe(200);

    const requesterContext = await browser.newContext({ storageState: requesterState });
    const ownerContext = await browser.newContext({ storageState: ownerState });
    try {
      const requesterPage = await requesterContext.newPage();
      await requesterPage.goto(`/booking/${id}/details`);
      await expect(requesterPage.getByText('IN_PROGRESS', { exact: true })).toBeVisible();
      await expect(requesterPage.getByRole('button', { name: 'Submit review' })).toHaveCount(0);
      expect((await requesterApi.post(`${bookingBase}/${id}/review`, { data: { rating: 3 } })).status()).toBe(409);

      const ownerPage = await ownerContext.newPage();
      await ownerPage.goto(`/booking/${id}/submit-proof`);
      await expect(ownerPage.getByRole('heading', { name: /Submit Proof of Job/ })).toBeVisible();
      await ownerPage.locator('input[type="file"]').setInputFiles(proof);
      const releaseResponse = ownerPage.waitForResponse(response =>
        response.url().endsWith(`${bookingBase}/${id}/submit-proof`) && response.request().method() === 'POST',
      );
      await ownerPage.getByRole('button', { name: 'Submit Proof & Request Release' }).click();
      const release = await releaseResponse;
      expect(release.status()).toBe(202);
      expect((await release.json()).status).toBe('PENDING');

      const afterProof = await getBooking(id);
      expect(['IMPLEMENTED', 'COMPLETED']).toContain(afterProof.status);
      if (afterProof.status === 'IMPLEMENTED') {
        expect((await requesterApi.post(`${bookingBase}/${id}/review`, { data: { rating: 3 } })).status()).toBe(409);
      }
      await expect.poll(async () => {
        const booking = await getBooking(id);
        return [booking.status, booking.escrowStatus, booking.latestPaymentStatus];
      }, { timeout: 60_000, intervals: [500, 1000, 2000] }).toEqual(['COMPLETED', 'RELEASED', 'COMPLETED']);
      await requesterPage.reload();
      await expect(requesterPage.getByRole('button', { name: 'Submit review' })).toBeVisible();
      await expect(requesterPage.getByRole('link', { name: /View proof of job/ })).toBeVisible();
      expect((await getBooking(id)).review ?? null).toBeNull();
      return await getBooking(id);
    } finally {
      await requesterContext.close();
      await ownerContext.close();
    }
  }

  test.beforeAll(async () => {
    await registerUser(requester);
    await registerUser(owner);
    await registerUser(outsider);
    const requesterToken = await loginAndGetToken(requester.username, requester.password);
    const ownerToken = await loginAndGetToken(owner.username, owner.password);
    const outsiderToken = await loginAndGetToken(outsider.username, outsider.password);
    adminToken = await loginAndGetToken(ADMIN.username, ADMIN.password);
    writeStorageState(requesterState, requesterToken, requester.username);
    writeStorageState(ownerState, ownerToken, owner.username);
    const authenticatedApi = (token: string) => request.newContext({
      baseURL: FRONTEND_URL,
      extraHTTPHeaders: { Authorization: `Bearer ${token}` },
    });
    requesterApi = await authenticatedApi(requesterToken);
    ownerApi = await authenticatedApi(ownerToken);
    outsiderApi = await authenticatedApi(outsiderToken);
    adminApi = await authenticatedApi(adminToken);
    anonymousApi = await request.newContext({ baseURL: FRONTEND_URL });

    const categories = await requesterApi.get('/products/categories/metadata');
    expect(categories.status()).toBe(200);
    const category = (await categories.json())[0];
    expect(category?.id).toBeTruthy();
    for (const name of [`Review TaskMaster ${runId}`, `Other TaskMaster ${runId}`]) {
      const created = await adminApi.post('/products', {
        data: {
          name, age: 30, photo: '', location: 'Chicago, IL', rating: 4.9,
          jobCategories: [category.id], description: 'Real-stack review test profile.',
          hourlyRateUsd: 50, ownerUsername: owner.username,
        },
      });
      expect(created.ok()).toBe(true);
      const profile = await created.json();
      if (!taskMaster) taskMaster = profile;
      else otherTaskMaster = profile;
      const listed = await anonymousApi.get('/products', { params: { name } });
      expect(listed.ok()).toBe(true);
      expect(await listed.json()).toEqual([expect.objectContaining({ id: profile.id })]);
    }
    await expect.poll(async () => {
      const response = await requesterApi.get(`/payment-service/api/wallet/${requester.username}`);
      return response.ok() && (await response.json()).balance >= 150;
    }, { timeout: 60_000, intervals: [500, 1000, 2000] }).toBe(true);
    await expect.poll(async () =>
      (await ownerApi.get(`/payment-service/api/wallet/${owner.username}`)).status(),
    { timeout: 60_000, intervals: [500, 1000, 2000] }).toBe(200);
  });

  test.afterAll(async () => {
    try {
      if (adminToken) {
        for (const user of [requester, owner, outsider]) await deleteUserAsAdmin(adminToken, user.username);
      }
      const createdProfiles = [taskMaster, otherTaskMaster].filter(Boolean);
      if (createdProfiles.length > 0) {
        await expect.poll(async () => Promise.all(createdProfiles.map(async ({ name }) => {
          const listed = await anonymousApi.get('/products', { params: { name } });
          return listed.ok() ? await listed.json() : null;
        })), { timeout: 30_000, message: 'Review fixtures should disappear from the catalog after owner deletion' })
          .toEqual(createdProfiles.map(() => []));
      }
    } finally {
      for (const api of [requesterApi, ownerApi, outsiderApi, adminApi, anonymousApi]) await api?.dispose();
      for (const state of [requesterState, ownerState]) {
        if (fs.existsSync(state)) fs.unlinkSync(state);
      }
    }
  });

  test('completed booking permits an optional extreme review; failures and duplicates cannot affect money or proof', async ({ browser }) => {
    firstBooking = await completeBooking(browser, 0);
    const beforeBalances = await walletBalances();
    const context = await browser.newContext({ storageState: requesterState });
    try {
      const page = await context.newPage();
      await page.goto(`/product/${taskMaster.id}`);
      await expect(page.getByLabel('Customer review summary')).toContainText('No reviews yet');
      await expect(page.getByLabel('Customer review summary')).not.toContainText('4.9');
      await page.goto(`/booking/${firstBooking.id}/details`);
      await page.getByRole('radio', { name: '1 star', exact: true }).check();
      await page.getByRole('textbox', { name: /^Comment/ }).fill('   ');
      await page.getByRole('button', { name: 'Submit review' }).click();
      await expect(page.getByRole('alert')).toContainText('A comment is required');
      expect((await getBooking(firstBooking.id)).review ?? null).toBeNull();
      expect((await requesterApi.post(`${bookingBase}/${firstBooking.id}/review`, {
        data: { rating: 1, comment: '  ' },
      })).status()).toBe(400);

      const comment = `Completed but arrived late (${runId}).`;
      await page.getByRole('textbox', { name: /^Comment/ }).fill(comment);
      const reviewRoute = `**${bookingBase}/${firstBooking.id}/review`;
      await page.route(reviewRoute, route => route.abort(), { times: 1 });
      await page.getByRole('button', { name: 'Submit review' }).click();
      await expect(page.getByRole('alert')).toContainText('Unable to save your review');
      await expect(page.getByRole('textbox', { name: /^Comment/ })).toHaveValue(comment);
      await openProof(page);
      expect(await walletBalances()).toEqual(beforeBalances);

      const savedResponse = page.waitForResponse(response =>
        response.url().endsWith(`${bookingBase}/${firstBooking.id}/review`) && response.request().method() === 'POST',
      );
      await page.getByRole('button', { name: 'Submit review' }).click();
      const saved = await savedResponse;
      expect(saved.status()).toBe(201);
      firstReview = await saved.json();
      await expect(page.getByRole('region', { name: 'Saved review' })).toContainText(comment);
      await page.reload();
      await expect(page.getByRole('region', { name: 'Saved review' })).toContainText(comment);
      await expect(page.getByRole('button', { name: 'Submit review' })).toHaveCount(0);
      await openProof(page);

      const identical = await requesterApi.post(`${bookingBase}/${firstBooking.id}/review`, {
        data: { rating: 1, comment: `  ${comment}  ` },
      });
      expect(identical.status()).toBe(200);
      expect(await identical.json()).toEqual(firstReview);
      expect((await requesterApi.post(`${bookingBase}/${firstBooking.id}/review`, {
        data: { rating: 3, comment: 'Attempted replacement' },
      })).status()).toBe(409);
      for (const api of [ownerApi, outsiderApi, adminApi]) {
        expect((await api.post(`${bookingBase}/${firstBooking.id}/review`, { data: { rating: 3 } })).status()).toBe(403);
      }
      expect((await anonymousApi.post(`${bookingBase}/${firstBooking.id}/review`, { data: { rating: 3 } })).status()).toBe(401);
      const reloaded = await getBooking(firstBooking.id);
      expect(reloaded.review).toEqual(firstReview);
      const { review: _review, ...unchanged } = reloaded;
      const { review: _originalReview, ...original } = firstBooking;
      expect(unchanged).toEqual(original);
      expect(await walletBalances()).toEqual(beforeBalances);

      await page.goto(`/product/${taskMaster.id}`);
      await expect(page.getByLabel('Customer review summary')).toContainText('1.0 out of 5 (1 review)');
      await expect(page.getByRole('region', { name: 'Customer reviews' }).getByText(comment, { exact: true })).toHaveCount(1);
      await page.goto(`/product/${otherTaskMaster.id}`);
      await expect(page.getByLabel('Customer review summary')).toContainText('No reviews yet');
      await expect(page.getByText(comment, { exact: true })).toHaveCount(0);
      expect((await readReviews(otherTaskMaster.id)).totalCount).toBe(0);
    } finally {
      await context.close();
    }
  });

  test('a separate mid-range review saves without a comment and appears newest first', async ({ browser }) => {
    const booking = await completeBooking(browser, 1);
    const beforeBalances = await walletBalances();
    const context = await browser.newContext({ storageState: requesterState });
    try {
      const page = await context.newPage();
      await page.goto(`/booking/${booking.id}/details`);
      await page.getByRole('radio', { name: '3 stars', exact: true }).check();
      await expect(page.getByRole('textbox', { name: /^Comment/ })).not.toHaveAttribute('required');
      await page.getByRole('button', { name: 'Submit review' }).click();
      await expect(page.getByRole('region', { name: 'Saved review' })).toBeVisible();
      secondReview = (await getBooking(booking.id)).review!;
      expect(secondReview.comment).toBeNull();
      expect(secondReview.rating).toBe(3);
      await page.reload();
      await expect(page.getByRole('region', { name: 'Saved review' })).toBeVisible();
      await openProof(page);
      expect(await walletBalances()).toEqual(beforeBalances);
      await page.goto(`/product/${taskMaster.id}`);
      await expect(page.getByLabel('Customer review summary')).toContainText('2.0 out of 5 (2 reviews)');
      const items = page.getByRole('region', { name: 'Customer reviews' }).getByRole('listitem');
      await expect(items).toHaveCount(2);
      await expect(items.first().getByLabel('3 out of 5 stars')).toBeVisible();
      await expect(items.last().getByLabel('1 out of 5 stars')).toBeVisible();
    } finally {
      await context.close();
    }
  });

  test('closing a completed booking without reviewing preserves proof and payment, including after reload', async ({ browser }) => {
    const booking = await completeBooking(browser, 2);
    const beforeBalances = await walletBalances();
    const context = await browser.newContext({ storageState: requesterState });
    try {
      const page = await context.newPage();
      await page.goto(`/booking/${booking.id}/details`);
      await expect(page.getByRole('button', { name: 'Submit review' })).toBeVisible();
      await openProof(page);
      await page.getByRole('button', { name: 'Close dialog' }).click();
      await expect(page).toHaveURL(/\/$/);
      await page.goto(`/booking/${booking.id}/details`);
      await page.reload();
      await expect(page.getByRole('button', { name: 'Submit review' })).toBeVisible();
      await openProof(page);
      expect(await getBooking(booking.id)).toEqual(booking);
      expect(await walletBalances()).toEqual(beforeBalances);
      expect((await readReviews()).totalCount).toBe(2);

      const reviewRoute = `**/calendar-service/api/taskmasters/${taskMaster.id}/reviews?*`;
      await page.route(reviewRoute, route => route.abort(), { times: 1 });
      await page.goto(`/product/${taskMaster.id}`);
      await expect(page.getByRole('alert')).toContainText('Unable to load customer reviews');
      await expect(page.getByRole('link', { name: /Book Now/ })).toHaveAttribute('href', `/booking/${taskMaster.id}`);
      await page.getByRole('button', { name: 'Retry reviews' }).click();
      await expect(page.getByLabel('Customer review summary')).toContainText('2.0 out of 5 (2 reviews)');
    } finally {
      await context.close();
    }
  });

  test('public paging keeps all-review summaries and exposes only safe review fields', async () => {
    const newest = await readReviews(taskMaster.id, 1, 1);
    const older = await readReviews(taskMaster.id, 2, 1);
    expect(newest.items).toEqual([secondReview]);
    expect(older.items).toEqual([firstReview]);
    for (const result of [newest, older]) {
      expect(result.totalCount).toBe(2);
      expect(result.averageRating).toBe(2);
      expect(Object.keys(result.items[0]).sort()).toEqual(publicReviewKeys);
    }
    expect((await readReviews(taskMaster.id, 3, 1)).items).toEqual([]);
    const timetable = await outsiderApi.get(`${bookingBase}/taskmasters/${taskMaster.id}/timetable`);
    expect(timetable.status()).toBe(200);
    for (const booking of await timetable.json()) expect(booking.review ?? null).toBeNull();
  });
});
