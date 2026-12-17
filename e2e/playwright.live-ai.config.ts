import { defineConfig, devices } from '@playwright/test';

const baseURL = process.env.AI_LIVE_FRONTEND_URL;

export default defineConfig({
  testDir: './live',
  grep: /@live-ai/,
  workers: 1,
  retries: 0,
  timeout: 570_000,
  reporter: 'list',
  use: {
    ...devices['Desktop Chrome'],
    baseURL,
    headless: true,
    trace: 'off',
    screenshot: 'off',
    video: 'off',
  },
});
