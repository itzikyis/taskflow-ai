import { test, expect, type Page } from '@playwright/test';

interface StubTask {
  id: string;
  title: string;
}

const USER = {
  accessToken: 'e2e-token',
  userId: 'user-1',
  email: 'e2e@example.test',
  displayName: 'E2E User',
};

/** Stubs the backend with an in-memory task list, so the UI flows run without an API or database. */
async function stubApi(page: Page) {
  let tasks: StubTask[] = [];

  await page.route(
    url => url.pathname.startsWith('/api/'),
    async route => {
      const request = route.request();
      const { pathname } = new URL(request.url());

      if (pathname === '/api/auth/login') return route.fulfill({ json: USER });

      if (pathname === '/api/tasks' && request.method() === 'POST') {
        const task = {
          description: null,
          dueDate: null,
          ...request.postDataJSON(),
          id: `task-${tasks.length + 1}`,
          status: 'Todo',
          assignedToUserId: null,
          createdByUserId: USER.userId,
          createdAt: new Date().toISOString(),
          updatedAt: null,
          columnId: null,
        };
        tasks = [...tasks, task];
        return route.fulfill({ status: 201, json: task.id });
      }
      if (pathname === '/api/tasks') return route.fulfill({ json: tasks });

      if (pathname.startsWith('/api/tasks/') && request.method() === 'DELETE') {
        tasks = tasks.filter(t => !pathname.endsWith(`/${t.id}`));
        return route.fulfill({ status: 204 });
      }
      return route.fulfill({ json: [] });
    },
  );
}

async function createTask(page: Page, title: string) {
  await page.getByRole('button', { name: '+ New task' }).first().click();
  await page.getByLabel('Title *').fill(title);
  await page.getByRole('button', { name: 'Create task' }).click();
}

test.describe('Task management', () => {
  test.beforeEach(async ({ page }) => {
    await stubApi(page);
    await page.goto('/');
    await page.getByLabel('Email address').fill(USER.email);
    await page.getByLabel('Password').fill('not-a-real-password');
    await page.getByRole('button', { name: /sign in/i }).click();
  });

  test('shows the task list after signing in', async ({ page }) => {
    await expect(page.getByRole('heading', { name: 'My Tasks' })).toBeVisible();
  });

  test('creates a new task', async ({ page }) => {
    await createTask(page, 'E2E task created by Playwright');

    await expect(page.getByRole('row', { name: /E2E task created by Playwright/ })).toBeVisible();
  });

  test('deletes a task', async ({ page }) => {
    await createTask(page, 'Task to delete');
    const row = page.getByRole('row', { name: /Task to delete/ });

    await row.getByRole('button', { name: 'Delete' }).click();

    await expect(row).toHaveCount(0);
  });
});
