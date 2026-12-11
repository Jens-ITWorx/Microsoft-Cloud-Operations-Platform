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

test("M5 Exchange connect, inventory and mailbox detail expose metadata without content", async ({ page }) => {
  await ensureExchangeInventory(page);
  await page.goto("/mailboxes?q=mock-mailbox-001");

  await expect(page.getByRole("heading", { name: "Mailboxinventaris" })).toBeVisible();
  const row = page.getByRole("row").filter({ hasText: "Northwind Mailbox 001" });
  await expect(row).toContainText("SharedMailbox");
  await expect(row).toContainText("Extern actief");
  await row.getByRole("link", { name: "Open Northwind Mailbox 001" }).click();

  await expect(page.getByRole("heading", { name: "Northwind Mailbox 001" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Quota en gebruik" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Automatisch antwoord" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Delegaties" })).toBeVisible();
  await expect(page.getByRole("table")).toContainText("FullAccess");
  await expect(page.getByText(/berichtteksten worden niet opgeslagen/i)).toBeVisible();

  const body = (await page.locator("body").innerText()).toLowerCase();
  expect(body).not.toContain("internalmessage");
  expect(body).not.toContain("externalmessage");
  expect(body).not.toContain("access_token");
  expect(body).not.toContain("refresh_token");
});

test("M5 alias and delegation actions use preview, confirmation, validation and audit pipeline", async ({ page }) => {
  await ensureExchangeInventory(page);
  await ensureChangeMode(page);
  await page.goto("/mailboxes?q=mock-mailbox-002");
  await page.getByRole("link", { name: "Open Northwind Mailbox 002" }).click();

  const actions = page.getByRole("region", { name: "Mailboxacties" });
  await actions.getByRole("combobox", { name: "Actie" }).selectOption("ACT-MBX-007");
  await actions.getByRole("textbox", { name: "SMTP-alias" }).fill("browser.alias@northwind.example");
  await actions.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurde M5 browseralias");
  await actions.getByRole("button", { name: "Impact previewen" }).click();
  await expect(actions.getByRole("region", { name: "Mailboxactiepreview" })).toContainText("ready");
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(page.getByText(/browser.alias@northwind.example/)).toBeVisible();

  await actions.getByRole("combobox", { name: "Actie" }).selectOption("ACT-MBX-001");
  await actions.getByRole("combobox", { name: "Gebruiker of trustee" }).selectOption({ index: 1 });
  await actions.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurde M5 Full Access delegatie");
  await actions.getByRole("button", { name: "Impact previewen" }).click();
  await actions.getByLabel(/Typ exact: Northwind Mailbox 002/).fill("Northwind Mailbox 002");
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(page.getByRole("table")).toContainText("FullAccess");

  await actions.getByRole("combobox", { name: "Actie" }).selectOption("ACT-MBX-008");
  await actions.getByRole("textbox", { name: "SMTP-alias" }).fill("mailbox.002@northwind.example");
  await actions.getByRole("textbox", { name: "Reden" }).fill("Primary SMTP moet server-side beschermd blijven");
  await actions.getByRole("button", { name: "Impact previewen" }).click();
  await expect(actions.getByRole("region", { name: "Mailboxactiepreview" })).toContainText("blocked");
  await expect(actions).toContainText("mailbox.primarySmtpRemovalBlocked");

  const storageAndBody = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(storageAndBody.local).toEqual([]);
  expect(storageAndBody.session).toEqual([]);
  expect(storageAndBody.body).not.toContain("access_token");
  expect(storageAndBody.body).not.toContain("refresh_token");
});

test("M5 Exchange disconnect preserves cached reads and the healthy Graph provider", async ({ page }) => {
  await ensureExchangeInventory(page);
  await page.goto("/settings/providers");
  const exchange = providerCard(page, "Exchange Online");
  await exchange.getByRole("button", { name: "Verbinding verbreken" }).click();
  await expect(exchange).toContainText("Uitgeschakeld");
  await expect(providerCard(page, "Microsoft Graph")).toContainText("Verbonden");

  await page.goto("/mailboxes?q=mock-mailbox-012");
  await expect(page.getByRole("row").filter({ hasText: "Northwind Mailbox 012" })).toBeVisible();
  await expect(page.getByText("Alleen lezen", { exact: true })).toBeVisible();
  await expect(page.getByText(/cachedata/i)).toBeVisible();
});

async function ensureExchangeInventory(page: Page) {
  await page.goto("/settings/providers");
  let exchange = providerCard(page, "Exchange Online");
  await expect(exchange).toContainText(/Verbonden|Uitgeschakeld|Verminderd|Niet gekoppeld/);
  if (!(await exchange.getByText("Verbonden", { exact: true }).isVisible())) {
    await exchange.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
    await expect(page).toHaveURL(/\/settings\/providers$/);
    exchange = providerCard(page, "Exchange Online");
    await expect(exchange.getByText("Verbonden", { exact: true })).toBeVisible();
  }

  await page.getByText("Inventaris vernieuwen", { exact: true }).click();
  await page.getByRole("combobox", { name: "Provider", exact: true }).selectOption("exchange");
  await expect(page.getByRole("textbox", { name: "Inventoryscope" })).toHaveValue("mailboxes");
  await page.getByRole("combobox", { name: "Syncmodus" }).selectOption("full");
  await page.getByRole("button", { name: "Inventory starten" }).click();
  const run = page.getByRole("region", { name: "Inventory-runstatus" });
  await expect(run).toContainText("Geslaagd", { timeout: 20_000 });
  const discoveredCount = run.getByText("discovered", { exact: true }).locator("..").locator("strong");
  await expect(discoveredCount).toHaveText(String(75 * demoScale));
}

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill("M5 browser acceptance");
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
