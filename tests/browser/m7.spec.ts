import { expect, type Page, test } from "@playwright/test";

function providerCard(page: Page, name: string) {
  return page.getByRole("heading", { name, exact: true }).locator("xpath=ancestor::section[1]");
}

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

test("M7 workflow registry exposes immutable server definitions", async ({ page }) => {
  await page.goto("/operations/workflows");

  await expect(page.getByRole("heading", { name: "Persistente workflows" })).toBeVisible();
  const workflows = page.getByRole("region", { name: "Beschikbare workflows" });
  await expect(workflows).toContainText("WF-ONB-001");
  await expect(workflows).toContainText("WF-OFF-001");
  await expect(workflows).toContainText("WF-BULK-LIC-001");
  await expect(workflows).toContainText("WF-HEALTH-001");
  await expect(workflows).toContainText("actuele versie 1");
  await expect(workflows).toContainText("actuele versie 2 · 1 oudere versie(s)");
  await expect(workflows.getByRole("link", { name: "Workflow starten" })).toHaveCount(4);
});

test("M7 onboarding composes typed operations into a persistent run and report", async ({ page }) => {
  await ensureWorkflowPrerequisites(page);
  await page.goto("/operations/onboarding/new");

  await expect(page.getByRole("heading", { name: "Gebruiker onboarden" })).toBeVisible();
  await page.getByRole("textbox", { name: "Weergavenaam" }).fill("Browser Workflow User");
  await page.getByRole("textbox", { name: "User principal name" }).fill("m7.browser.user@northwind.example");
  await page.getByRole("textbox", { name: "Gebruikslocatie" }).fill("BE");
  await page.getByRole("listbox", { name: "Directe groepen" }).selectOption({ index: 0 });
  await page.getByRole("listbox", { name: "Directe licenties" }).selectOption({ index: 0 });
  await page.getByRole("textbox", { name: "Operationele reden" }).fill("Aantoonbare M7 browseronboarding");
  await page.getByRole("button", { name: "Preflight en preview uitvoeren" }).click();

  await expect(page.getByText("ready", { exact: true })).toBeVisible();
  const stepPlan = page.getByRole("list", { name: "Workflowstappen" });
  await expect(stepPlan).toContainText("create-user");
  await expect(stepPlan).toContainText("assign-licenses");
  await expect(stepPlan).toContainText("add-groups");
  const confirmation = page.getByLabel(/Typ exact Browser Workflow User/);
  await confirmation.fill("Browser workflow user");
  await expect(page.getByRole("button", { name: "Workflow persistent starten" })).toBeDisabled();
  await confirmation.fill("Browser Workflow User");
  await page.getByRole("button", { name: "Workflow persistent starten" }).click();

  await expect(page).toHaveURL(/\/operations\/workflows\/[0-9a-f-]+$/);
  await expect(page.getByRole("heading", { name: "Workflowrun" })).toBeVisible();
  await expect(page.getByText("Geslaagd", { exact: true }).first()).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole("heading", { name: "Technisch terminal rapport" })).toBeVisible({ timeout: 60_000 });
  await expect(page.getByText("Geen onopgeloste items.")).toBeVisible();

  const storageAndBody = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(storageAndBody.local).toEqual([]);
  expect(storageAndBody.session).toEqual([]);
  expect(storageAndBody.body).not.toContain("access_token");
  expect(storageAndBody.body).not.toContain("refresh_token");
  expect(storageAndBody.body).not.toContain("password");
});

test("M7 offboarding blocks a protected emergency account server-side", async ({ page }) => {
  await ensureWorkflowPrerequisites(page);
  await page.goto("/operations/offboarding/new");

  await expect(page.getByRole("heading", { name: "Gebruiker offboarden" })).toBeVisible();
  const userSearch = page.getByRole("combobox", { name: "Gebruiker zoeken" });
  await userSearch.fill("Mila Jansen");
  const firstCandidate = page
    .getByRole("listbox", { name: "Gevonden gebruikers" })
    .getByRole("option", { name: /Mila Jansen/ })
    .first();
  await expect(firstCandidate).toBeVisible();
  await firstCandidate.click();
  await expect(page.getByText(/Geselecteerd doel: Mila Jansen/)).toBeVisible();

  await userSearch.fill("mock-breakglass-01");
  await expect(page.getByText("Selecteer één gebruiker uit de gefilterde lijst.", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Preflight en preview uitvoeren" })).toBeDisabled();
  const emergencyAccount = page
    .getByRole("listbox", { name: "Gevonden gebruikers" })
    .getByRole("option", { name: /Emergency Access 01.*emergency\.access\.01@northwind\.example.*[0-9a-f-]{36}/i });
  await expect(emergencyAccount).toBeVisible();
  await userSearch.press("ArrowDown");
  await userSearch.press("Enter");
  const selectedTarget = page.getByRole("status").filter({ hasText: "Geselecteerd doel: Emergency Access 01" });
  await expect(selectedTarget).toContainText("emergency.access.01@northwind.example");
  await expect(selectedTarget).toContainText(/[0-9a-f-]{36}/i);
  await page.getByRole("textbox", { name: "Operationele reden" }).fill("Negatieve M7 protected-account browsertest");
  await page.getByRole("button", { name: "Preflight en preview uitvoeren" }).click();

  await expect(page.getByText("blocked", { exact: true })).toBeVisible();
  await expect(page.getByText(/workflow\.protectedObject/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Workflow persistent starten" })).toHaveCount(0);
});

async function ensureWorkflowPrerequisites(page: Page) {
  await page.goto("/settings/providers");
  for (const providerName of ["Microsoft Graph", "Exchange Online"]) {
    let provider = providerCard(page, providerName);
    if (!(await provider.getByText("Verbonden", { exact: true }).isVisible())) {
      await provider.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
      await expect(page).toHaveURL(/\/settings\/providers$/);
      provider = providerCard(page, providerName);
      await expect(provider.getByText("Verbonden", { exact: true })).toBeVisible();
    }
  }

  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) !== "change") {
    await mode.selectOption("change");
    await page.getByRole("textbox", { name: "Reden voor change" }).fill("M7 browser acceptance");
    await Promise.all([
      page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
      page.getByRole("button", { name: "Toepassen" }).click(),
    ]);
    await expect(mode).toHaveValue("change");
  }

  await page.waitForLoadState("networkidle");
  await page.goto("/licensing", { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Licenties en serviceplannen" })).toBeVisible();
  const seededSku = page.getByRole("row").filter({ hasText: "MCOP_M365_E3" });
  if ((await seededSku.count()) === 0) {
    await page.getByRole("button", { name: "Volledige sync" }).click();
    await expect(seededSku).toBeVisible({ timeout: 20_000 });
  }
}
