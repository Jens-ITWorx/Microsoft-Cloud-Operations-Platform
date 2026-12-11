import { expect, type Page, test } from "@playwright/test";

test.beforeEach(async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  page.on("console", (message) => {
    if (message.type() === "error") errors.push(message.text());
  });
  (page as Page & { browserErrors?: string[] }).browserErrors = errors;
});

test.afterEach(async ({ page }) => {
  expect((page as Page & { browserErrors?: string[] }).browserErrors ?? []).toEqual([]);
});

function localDateInput(date: Date): string {
  const offset = date.getTimezoneOffset();
  return new Date(date.getTime() - offset * 60_000).toISOString().slice(0, 16);
}

test("Operationsplatform plant en start een persistente readback-only healthworkflow", async ({ page }) => {
  await page.goto("/operations");
  await expect(page.getByRole("heading", { name: "Operationsplatform" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Maintenance window" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Approvals" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Mijn taken" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Notification hub" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Lifecycle jobs" })).toBeVisible();

  await page.getByLabel("Werkmodus").selectOption("planning");
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(page.getByText("Planningsmodus", { exact: true })).toBeVisible();

  const scheduleForm = page.getByRole("heading", { name: "Schedule maken" }).locator("xpath=ancestor::section[1]");
  await scheduleForm.getByLabel("Naam").fill("Browser tenant health");
  await scheduleForm.getByLabel("Uitvoermoment").fill(localDateInput(new Date(Date.now() + 60_000)));
  await scheduleForm.getByRole("button", { name: "Schedule bevestigen" }).click();

  const schedules = page.getByRole("heading", { name: "Schedules & occurrences" }).locator("xpath=ancestor::section[1]");
  await expect(schedules.getByText("Browser tenant health", { exact: true })).toBeVisible();
  const scheduleCard = schedules.getByText("Browser tenant health", { exact: true }).locator("xpath=ancestor::li[1]");
  await scheduleCard.getByRole("button", { name: "Nu uitvoeren" }).click();
  await expect(scheduleCard.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(scheduleCard).toContainText("Verse revalidation is geslaagd");
  await expect(scheduleCard.getByRole("link", { name: "Open workflowrun" })).toBeVisible();

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session.filter((key) => !key.startsWith("__next_debug_channel:"))).toEqual([]);
  expect(exposure.body).not.toContain("access_token");
  expect(exposure.body).not.toContain("refresh_token");
  expect(exposure.body).not.toContain("client_secret");
});

test("Operationsplatform toont separation of duties, notification, saved view en lifecycle", async ({ page }) => {
  await page.goto("/operations");
  await page.getByLabel("Werkmodus").selectOption("planning");
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);

  const windowForm = page.getByRole("heading", { name: "Maintenance window" }).locator("xpath=ancestor::section[1]");
  await windowForm.getByLabel("Naam").fill("Browser offboarding window");
  await windowForm.getByLabel("Start", { exact: true }).fill(localDateInput(new Date(Date.now() + 30 * 60_000)));
  await windowForm.getByLabel("Einde", { exact: true }).fill(localDateInput(new Date(Date.now() + 90 * 60_000)));
  await windowForm.getByRole("button", { name: "Window vastleggen" }).click();
  await expect(windowForm.getByText("Browser offboarding window", { exact: true })).toBeVisible();

  const usersResponse = await page.request.get("/api/v1/users?pageSize=5");
  expect(usersResponse.ok()).toBeTruthy();
  const users = await usersResponse.json() as { items: Array<{ id: string }> };
  expect(users.items.length).toBeGreaterThan(0);

  const scheduleForm = page.getByRole("heading", { name: "Schedule maken" }).locator("xpath=ancestor::section[1]");
  await scheduleForm.getByLabel("Naam").fill("Browser approved offboarding");
  await scheduleForm.getByLabel("Target").selectOption("offboarding");
  await scheduleForm.getByLabel("Gebruiker-ID").fill(users.items[0].id);
  await scheduleForm.getByLabel("Maintenance window").selectOption({ label: "Browser offboarding window" });
  await scheduleForm.getByLabel("Uitvoermoment").fill(localDateInput(new Date(Date.now() + 60 * 60_000)));
  await scheduleForm.getByRole("button", { name: "Schedule bevestigen" }).click();

  const approvals = page.getByRole("heading", { name: "Approvals" }).locator("xpath=ancestor::section[1]");
  await expect(approvals.getByText("WF-OFF-001 v1", { exact: true })).toBeVisible();
  await approvals.getByRole("button", { name: "Goedkeuren" }).first().click();
  await expect(page.getByText(/requester mag de eigen schedule-intentie niet goedkeuren/i)).toBeVisible();
  const pageState = page as Page & { browserErrors?: string[] };
  pageState.browserErrors = (pageState.browserErrors ?? []).filter(
    (message) => !message.includes("403 (Forbidden)"),
  );
  await windowForm.getByRole("button", { name: "Window annuleren" }).click();
  await expect(windowForm.getByText("cancelled", { exact: true })).toBeVisible();

  const notifications = page.getByRole("heading", { name: "Notification hub" }).locator("xpath=ancestor::section[1]");
  await notifications.getByLabel("Operationele melding").fill("Browsercontrole: veilig onderhoud voorbereid.");
  await notifications.getByRole("button", { name: "Plaatsen" }).click();
  await expect(notifications.getByText("Browsercontrole: veilig onderhoud voorbereid.", { exact: true })).toBeVisible();
  await notifications.getByRole("button", { name: "Markeer gelezen" }).last().click();

  const views = page.getByRole("heading", { name: "Saved views" }).locator("xpath=ancestor::section[1]");
  await views.getByLabel("Viewnaam").fill("Browser open taken");
  await views.getByRole("button", { name: "Open/high opslaan" }).click();
  await expect(views.getByText("Browser open taken", { exact: true })).toBeVisible();

  const lifecycle = page.getByRole("heading", { name: "Lifecycle jobs" }).locator("xpath=ancestor::section[1]");
  await lifecycle.getByLabel("Policynaam").fill("Browser lifecycle review");
  await lifecycle.getByLabel("Inactief na dagen").fill("30");
  await lifecycle.getByRole("button", { name: "Reviewpolicy activeren" }).click();
  await expect(lifecycle.getByText("Browser lifecycle review", { exact: true })).toBeVisible();
  await expect(lifecycle.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });
  await lifecycle.getByRole("button", { name: "Policy pauzeren" }).click();
  await expect(lifecycle.getByRole("button", { name: "Policy activeren" })).toBeVisible();
});
