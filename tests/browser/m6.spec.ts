import { expect, type Page, test } from "@playwright/test";

const demoScale = positiveInteger(process.env.MCOP_DEMO_SCALE, 1);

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

test("M6 Azure connect, Resource Graph inventory and detail expose scope and dependencies", async ({ page }) => {
  await ensureAzureInventory(page);
  await page.goto("/azure?q=vm-prod-01");

  await expect(page.getByRole("heading", { name: "Azure-resource-inventaris" })).toBeVisible();
  const row = page.getByRole("row").filter({ hasText: "vm-prod-01" });
  await expect(row).toContainText("Northwind Production");
  await expect(row).toContainText("Productie");
  await expect(row).toContainText("running");
  await row.getByRole("link", { name: "Open vm-prod-01" }).click();

  await expect(page.getByRole("heading", { name: "vm-prod-01" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Azure-context" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Afhankelijkheden en scope" })).toBeVisible();
  await expect(page.getByRole("table")).toContainText("DEPENDS_ON");
  await expect(page.getByText(/Productieclassificatie verhoogt risico/i)).toBeVisible();

  const body = (await page.locator("body").innerText()).toLowerCase();
  expect(body).not.toContain("access_token");
  expect(body).not.toContain("refresh_token");
  expect(body).not.toContain("client_secret");
});

test("M6 production VM restart enforces live preview and exact typed confirmation", async ({ page }) => {
  await ensureAzureInventory(page);
  await ensureChangeMode(page);
  await page.goto("/azure?q=vm-prod-01");
  await page.getByRole("link", { name: "Open vm-prod-01" }).click();

  const actions = page.getByRole("region", { name: "Azure VM-acties" });
  await actions.getByRole("combobox", { name: "Actie" }).selectOption("ACT-AZVM-003");
  await actions.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurde M6 browserrestart");
  await actions.getByRole("button", { name: "Impact previewen" }).click();
  const preview = actions.getByRole("region", { name: "Azureactiepreview" });
  await expect(preview).toContainText("ready");
  await expect(preview).toContainText("Productie-impact");
  const confirmation = actions.getByLabel(/Typ exact: RESTART VM-PROD-01 IN PRODUCTION/);
  await confirmation.fill("RESTART VM-PROD-01 IN NONPRODUCTION");
  await expect(actions.getByRole("button", { name: "Bevestigen en uitvoeren" })).toBeDisabled();
  await confirmation.fill("RESTART VM-PROD-01 IN PRODUCTION");
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(actions).toContainText("PowerState/running");

  const browserStorage = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
  }));
  expect(browserStorage.local).toEqual([]);
  expect(browserStorage.session).toEqual([]);
});

test("M6 Azure disconnect preserves cached resource reads and healthy Graph", async ({ page }) => {
  await ensureAzureInventory(page);
  await page.goto("/settings/providers");
  const azure = providerCard(page, "Azure");
  await azure.getByRole("button", { name: "Verbinding verbreken" }).click();
  await expect(azure).toContainText("Uitgeschakeld");
  await expect(providerCard(page, "Microsoft Graph")).toContainText("Verbonden");

  await page.goto("/azure?q=vm-prod-01");
  await expect(page.getByRole("row").filter({ hasText: "vm-prod-01" })).toBeVisible();
  await expect(page.getByText("Alleen lezen", { exact: true })).toBeVisible();
  await expect(page.getByText(/cachedata/i)).toBeVisible();
});

async function ensureAzureInventory(page: Page) {
  await page.goto("/settings/providers");
  let azure = providerCard(page, "Azure");
  await expect(azure).toContainText(/Verbonden|Uitgeschakeld|Verminderd|Niet gekoppeld/);
  if (!(await azure.getByText("Verbonden", { exact: true }).isVisible())) {
    await azure.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
    await expect(page).toHaveURL(/\/settings\/providers$/);
    azure = providerCard(page, "Azure");
    await expect(azure.getByText("Verbonden", { exact: true })).toBeVisible();
  }

  await page.getByText("Inventaris vernieuwen", { exact: true }).click();
  await page.getByRole("combobox", { name: "Provider", exact: true }).selectOption("azure");
  await expect(page.getByRole("textbox", { name: "Inventoryscope" })).toHaveValue("resources");
  await page.getByRole("combobox", { name: "Syncmodus" }).selectOption("full");
  await page.getByRole("button", { name: "Inventory starten" }).click();
  const run = page.getByRole("region", { name: "Inventory-runstatus" });
  await expect(run).toContainText("Geslaagd", { timeout: 20_000 });
  const expectedResources = 10 + (80 * demoScale);
  const discoveredCount = run.getByText("discovered", { exact: true }).locator("..").locator("strong");
  await expect(discoveredCount).toHaveText(String(expectedResources));
}

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill("M6 browser acceptance");
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(mode).toHaveValue("change");
}

function positiveInteger(value: string | undefined, fallback: number) {
  const parsed = Number.parseInt(value ?? "", 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
}
