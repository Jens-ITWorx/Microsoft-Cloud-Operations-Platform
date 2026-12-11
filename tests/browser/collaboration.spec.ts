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
  try {
    await page.goto("/settings/providers");
    const exchange = providerCard(page, "Exchange Online");
    await expect(exchange).toBeVisible();
    if (await exchange.getByText("Verbonden", { exact: true }).isVisible()) {
      await exchange.getByRole("button", { name: "Verbinding verbreken" }).click();
      await expect(exchange).toContainText("Uitgeschakeld");
    }
  } finally {
    expect((page as Page & { browserErrors?: string[] }).browserErrors ?? []).toEqual([]);
  }
});

function collection(page: Page, name: string) {
  return page.getByRole("button").filter({ hasText: name });
}

function providerCard(page: Page, name: string) {
  return page.getByRole("heading", { name, exact: true }).locator("xpath=ancestor::section[1]");
}

test("Collaboration houdt providers onafhankelijk en verzamelt metadata zonder content of secrets", async ({ page }) => {
  await page.goto("/collaboration");
  await expect(page.getByRole("heading", { name: "Samenwerking, berichten en domeingezondheid" })).toBeVisible();
  await expect(page.getByText("Microsoft Graph", { exact: true })).toBeVisible();
  await expect(collection(page, "Teams")).toContainText("Beschikbaar");

  await page.getByRole("button", { name: "Beschikbare providers vernieuwen" }).click();
  await expect(collection(page, "Teams")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Channels en memberships")).toContainText("4 objecten", { timeout: 20_000 });
  await expect(collection(page, "SharePoint sites")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "OneDrive accounts")).toContainText("2 objecten", { timeout: 20_000 });

  const exchangeStatus = page
    .getByRole("heading", { name: "Exchange Online", exact: true })
    .locator("xpath=ancestor::div[contains(@class,'rounded-card')][1]");
  if (!(await exchangeStatus.getByText("Verbonden", { exact: true }).isVisible())) {
    await expect(page.getByRole("heading", { name: "Gedeeltelijk gestart" })).toBeVisible();
    await expect(page.getByText(/exchange-mailflow/)).toBeVisible();
    await ensureExchangeConnected(page);
    await page.goto("/collaboration");
  }

  await page.getByRole("button", { name: "Beschikbare providers vernieuwen" }).click();
  await expect(collection(page, "Mailflow")).toContainText("4 objecten", { timeout: 20_000 });
  await expect(collection(page, "Accepted domains")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "DKIM, SPF en DMARC")).toContainText("4 objecten", { timeout: 20_000 });
  await expect(collection(page, "DNS health")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Certificate health")).toContainText("2 objecten", { timeout: 20_000 });

  await collection(page, "Channels en memberships").click();
  await expect(page.getByText("Partner Delivery / Shared delivery — Adele Partner", { exact: true })).toBeVisible();
  await expect(page.getByText("channelEndpoint", { exact: true }).first()).toBeVisible();

  await collection(page, "Team settings en policydekking").click();
  await expect(page.getByText("unsupported", { exact: true }).first()).toBeVisible();
  await expect(page.getByText(/tenant\/user Teams PowerShell-policydekking/i)).toBeVisible();

  await collection(page, "DNS health").click();
  await expect(page.getByText("northwind-lab.example — DNS health", { exact: true })).toBeVisible();
  await expect(page.getByText("complete", { exact: true }).first()).toBeVisible();

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter((key) => !key.startsWith("__next_debug_channel:")),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  expect(exposure.body).not.toContain("access_token");
  expect(exposure.body).not.toContain("refresh_token");
  expect(exposure.body).not.toContain("messagebody");
  expect(exposure.body).not.toContain("privatekeypem");
});

test("Collaboration vernieuwt één allowlisted collectie en toont persistente runstatus", async ({ page }) => {
  await page.goto("/collaboration");
  await collection(page, "OneDrive accounts").click();
  await page.getByRole("button", { name: "Collectie vernieuwen" }).click();
  await expect(collection(page, "OneDrive accounts")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(page.getByText("Inactive User — OneDrive", { exact: true })).toBeVisible();
  await expect(page.getByText("collaboration-onedrive · succeeded", { exact: true }).first()).toBeVisible();
});

async function ensureExchangeConnected(page: Page) {
  await page.goto("/settings/providers");
  let exchange = providerCard(page, "Exchange Online");
  if (!(await exchange.getByText("Verbonden", { exact: true }).isVisible())) {
    await exchange.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
    await expect(page).toHaveURL(/\/settings\/providers$/);
    exchange = providerCard(page, "Exchange Online");
    await expect(exchange.getByText("Verbonden", { exact: true })).toBeVisible();
  }
}
