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

test("Configuration Recovery maakt een encrypted baseline zonder browser- of manifestlekkage", async ({ page }) => {
  test.setTimeout(90_000);
  await ensureConditionalAccessInventory(page);
  await ensureChangeMode(page);
  await page.goto("/configuration/recovery");

  await expect(page.getByRole("heading", {
    name: "Versleutelde baselines, verklaarbare drift en gecontroleerd herstel",
  })).toBeVisible();
  for (const profile of [
    "Conditional Access",
    "Exchange mailflow",
    "Intune device configuration",
    "Azure Policy assignments",
  ]) {
    await expect(page.getByRole("button", { name: new RegExp(profile) })).toBeVisible();
  }

  await createApprovedBaseline(page);
  await page.getByRole("button", { name: "Manifest" }).last().click();
  await expect(page.getByText("mcop.configurationBaseline.v1", { exact: false })).toBeVisible();

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter((key) => !key.startsWith("__next_debug_channel:")),
    html: document.documentElement.innerHTML.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  for (const forbidden of [
    "access_token",
    "refresh_token",
    "client_secret",
    "must-never-leak",
    "config-ca-policy-001",
  ]) {
    expect(exposure.html).not.toContain(forbidden);
  }
});

test("Canary failure compenseert en recoveryplaybooks blijven sequentieel", async ({ page }) => {
  test.setTimeout(90_000);
  await ensureConditionalAccessInventory(page);
  await ensureChangeMode(page);
  await page.goto("/configuration/recovery");
  const overviewResponse = await page.request.get("/api/v1/configuration/recovery");
  expect(overviewResponse.ok()).toBeTruthy();
  const overview = await overviewResponse.json() as {
    baselines: Array<{ profileCode: string; status: string }>;
  };
  if (!overview.baselines.some(
    (baseline) => baseline.profileCode === "identity-access" && baseline.status === "approved",
  )) {
    await createApprovedBaseline(page);
  }

  await page.getByLabel("Approved baseline").selectOption({ index: 1 });
  await page.getByRole("button", { name: "Mock drift snapshot" }).click();
  await expect(page.getByText("mockScenario", { exact: true }).first()).toBeVisible();
  await page.getByRole("button", { name: "Drift evalueren" }).click();
  await expect(page.getByText("driftDetected", { exact: true }).first()).toBeVisible();
  await page.getByRole("button", { name: "Controlled restore previewen" }).click();
  await expect(page.getByText("Frozen preview", { exact: true })).toBeVisible();

  const confirmationLabel = page.locator("label[for='configuration-confirmation'] span");
  const confirmationText = await confirmationLabel.innerText();
  const execute = page.getByRole("button", { name: "Mock controlled restore uitvoeren" });
  await expect(execute).toBeDisabled();
  await page.getByLabel(/Typ exact:/).fill(confirmationText);
  await page.locator("#recovery-scenario").selectOption("canaryFailure");
  await execute.click();
  await expect(page.getByText("failed", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("compensated", { exact: true }).first()).toBeVisible();
  await page.getByRole("button", { name: "Veilig opnieuw proberen" }).first().click();
  await expect(page.getByText("Geslaagd", { exact: true }).first()).toBeVisible();

  await page.getByRole("button", { name: "Start" }).nth(2).click();
  await expect(page.getByText(/Volgend checkpoint:/).first()).toBeVisible();
  await page.getByRole("button", { name: "Checkpoint geslaagd" }).first().click();
  await expect(page.getByText(/Volgend checkpoint:/).first()).toBeVisible();
});

async function ensureConditionalAccessInventory(page: Page) {
  await page.goto("/security/governance");
  const collection = page.getByRole("button").filter({ hasText: "Conditional Access" });
  let objectCount = await conditionalAccessObjectCount(page);
  if (objectCount < 2) {
    await page.getByRole("button", { name: "Alles vernieuwen" }).click();
    await expect.poll(
      () => conditionalAccessObjectCount(page),
      { timeout: 30_000 },
    ).toBeGreaterThanOrEqual(2);
    objectCount = await conditionalAccessObjectCount(page);
  }
  expect(objectCount).toBeGreaterThanOrEqual(2);
  await expect(collection).toContainText(`${objectCount} objecten`, { timeout: 30_000 });
}

async function conditionalAccessObjectCount(page: Page) {
  const response = await page.request.get("/api/v1/security/governance");
  expect(response.ok()).toBeTruthy();
  const snapshot = await response.json() as {
    sections: Array<{ code: string; items: unknown[] }>;
  };
  return snapshot.sections.find((section) => section.code === "conditionalAccess")?.items.length ?? 0;
}

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill(
    "Configuration Recovery browser acceptance",
  );
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(mode).toHaveValue("change");
}

async function createApprovedBaseline(page: Page) {
  await page.getByRole("button", { name: "Current snapshot vastleggen" }).click();
  const snapshot = page.getByLabel("Snapshot");
  await expect.poll(
    () => snapshot.locator("option").count(),
    { timeout: 15_000 },
  ).toBeGreaterThan(1);
  await snapshot.selectOption({ index: 1 });
  await page.getByRole("button", { name: "Baseline draft maken" }).click();
  await expect(page.getByText("draft", { exact: true }).last()).toBeVisible();
  await page.getByRole("button", { name: "Goedkeuren" }).last().click();
  await expect(page.getByText("approved", { exact: true }).last()).toBeVisible();
}
