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

function collection(page: Page, name: string) {
  return page.getByRole("button").filter({ hasText: name });
}

test("Security Operations houdt zeven providercollecties onafhankelijk en browser-safe", async ({ page }) => {
  test.setTimeout(90_000);
  await ensureAzureConnected(page);
  await page.goto("/security/operations");

  await expect(page.getByRole("heading", {
    name: "Providerhealth, incidentregie en evidence-gebonden containment",
  })).toBeVisible();
  await page.getByRole("button", { name: "Beschikbare collecties vernieuwen" }).click();

  for (const name of [
    "Microsoft 365 service health",
    "Azure service health",
    "Defender XDR incidents",
    "Defender XDR alerts",
    "Purview eDiscovery cases",
    "Purview retention labels",
    "Microsoft Sentinel incidents",
  ]) {
    await expect(collection(page, name)).toContainText("2 objecten", { timeout: 60_000 });
  }

  await collection(page, "Defender XDR incidents").click();
  await expect(page.getByText("Suspicious token activity", { exact: true })).toBeVisible();
  await expect(page.getByText(/security\.defender\.incidents\.read/)).toBeVisible();
  await expect(page.getByText("permission:SecurityIncident.Read.All", {
    exact: true,
  })).toBeVisible();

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
    "rawevidence",
    "vendorpost",
  ]) {
    expect(exposure.html).not.toContain(forbidden);
  }
});

test("Incident en evidence leveren een typed containmentpreview zonder autonome write", async ({ page }) => {
  await page.goto("/security/operations");
  await ensureChangeMode(page);
  const userResponse = await page.request.get("/api/v1/users?q=Mila%20Jansen");
  expect(userResponse.ok()).toBeTruthy();
  const users = await userResponse.json() as { items: Array<{ id: string; displayName: string }> };
  const targetId = users.items.find((item) => item.displayName === "Mila Jansen")?.id;
  expect(targetId).toBeTruthy();

  await page.getByLabel("Titel").fill("Browser containment investigation");
  await page.getByLabel("Severity").selectOption("high");
  await page.getByLabel("Samenvatting").fill(
    "Correlated mock signals require an operator-led evidence review.",
  );
  await page.getByRole("button", { name: "Incident registreren" }).click();
  await expect(page.getByRole("button", {
    name: /Browser containment investigation/,
  })).toBeVisible();

  await page.getByLabel("Managed-object-ID (optioneel)").fill(targetId!);
  await page.getByLabel("Doel van capture").fill(
    "Browser acceptance evidence for an explicit containment preview.",
  );
  await page.getByRole("button", { name: "Evidence vastleggen" }).click();
  await expect(page.getByText(/^content [a-f0-9]{64}$/i)).toBeVisible();
  await expect(page.getByText(/^chain [a-f0-9]{64}$/i)).toBeVisible();

  await page.getByLabel("Userobject-ID").fill(targetId!);
  await page.getByLabel("Evidence-artifact").selectOption({ index: 1 });
  await page.getByRole("button", { name: "Containment previewen" }).click();
  await expect(page.getByText(/ACT-USER-003/)).toBeVisible();
  await expect(page.getByText(/ACT-USER-001/)).toBeVisible();

  const confirmation = page.getByLabel(/Typ exact:/);
  const confirmationText = await page.locator("label[for='containment-confirmation'] span").innerText();
  const execute = page.getByRole("button", {
    name: "Revoke sessies en blokkeer aanmelding",
  });
  await expect(execute).toBeDisabled();
  await confirmation.fill(confirmationText);
  await expect(execute).toBeEnabled();
});

async function ensureAzureConnected(page: Page) {
  await page.goto("/settings/providers");
  let azure = page.getByRole("heading", { name: "Azure", exact: true })
    .locator("xpath=ancestor::section[1]");
  if (!(await azure.getByText("Verbonden", { exact: true }).isVisible())) {
    await azure.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
    await expect(page).toHaveURL(/\/settings\/providers$/);
    azure = page.getByRole("heading", { name: "Azure", exact: true })
      .locator("xpath=ancestor::section[1]");
    await expect(azure.getByText("Verbonden", { exact: true })).toBeVisible();
  }
}

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill(
    "Security Operations browser acceptance",
  );
  await Promise.all([
    page.waitForResponse((response) =>
      response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(mode).toHaveValue("change");
}
