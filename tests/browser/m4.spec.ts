import { expect, type Page, test } from "@playwright/test";

const demoScale = positiveInteger(process.env.MCOP_DEMO_SCALE, 1);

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

test("M4 license inventory shows capacity, assignment provenance and capability diagnostics", async ({ page }) => {
  await ensureLicenseInventory(page);

  await expect(page.getByRole("heading", { name: "Licenties en serviceplannen" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Licentiesamenvatting" })).toContainText("SKU's");
  await expect(page.getByRole("region", { name: "Licentiesamenvatting" })).toContainText("8");
  const capabilities = page.getByRole("heading", { name: "Capabilitydiagnose" }).locator("xpath=ancestor::section[1]");
  await expect(capabilities).toContainText("Inventory lezen");
  await expect(capabilities).toContainText("Beschikbaar");
  await expect(capabilities).toContainText("Direct toewijzen of verwijderen");
  const e3Row = page.getByRole("row").filter({ hasText: "MCOP_M365_E3" });
  await expect(e3Row).toContainText(`${72 * demoScale}/${90 * demoScale} · 80%`);
  await expect(e3Row.getByRole("cell").nth(3)).toHaveText(String(18 * demoScale));
  await expect(page.getByText(`${72 * demoScale} effectieve assignmentrecords; 3 groepsgeërfd.`)).toBeVisible();
});

test("M4 direct assignment uses preview, typed execution and validation without browser secrets", async ({ page }) => {
  await ensureLicenseInventory(page);
  await ensureChangeMode(page);
  await page.goto("/people/users?q=mock-user-080");
  await page.getByRole("link", { name: "Open Tess Smit 080" }).click();
  await page.getByRole("tab", { name: "Licenties" }).click();

  const action = page.getByRole("heading", { name: "Directe licentieactie" }).locator("xpath=ancestor::section[1]");
  await action.getByRole("combobox", { name: "Actie" }).selectOption("ACT-LIC-001");
  await action.getByRole("combobox", { name: "SKU" }).selectOption({ index: 1 });
  await action.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurde M4 browsertoewijzing");
  await action.getByRole("button", { name: "Impact previewen" }).click();
  await expect(action.getByText("ready", { exact: true })).toBeVisible();
  await expect(action).toContainText(/capaciteit|assignment/i);
  await action.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(action.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 20_000 });

  const storageAndBody = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(storageAndBody.local).toEqual([]);
  expect(storageAndBody.session).toEqual([]);
  expect(storageAndBody.body).not.toContain("access_token");
  expect(storageAndBody.body).not.toContain("refresh_token");
  expect(storageAndBody.body).not.toContain("licenseassignment.readwrite.all");
});

test("M4 bulk UI freezes a mixed target set and explains every blocked row", async ({ page }) => {
  await ensureLicenseInventory(page);
  await ensureChangeMode(page);
  await page.goto("/licensing/bulk");
  await expect(page.getByRole("heading", { name: "Directe licenties in bulk" })).toBeVisible();
  await page.getByRole("textbox", { name: "CSV-inhoud" }).fill(`user,operation,skuPartNumber,reason
mock-user-081,assign,MCOP_M365_E3,Goedgekeurde bulktoewijzing via browser
missing-user,assign,MCOP_M365_E3,Onoplosbare gebruiker blijft zichtbaar
mock-user-010,remove,MCOP_M365_E3,Groepsbron mag niet direct weg`);
  await page.getByRole("button", { name: "Veilig importeren" }).click();
  await expect(page.getByRole("heading", { name: "2. Mapping en validatie" })).toBeVisible();
  await expect(page.getByText(/user.*user/)).toBeVisible();
  await page.getByRole("button", { name: "Validatie en preview uitvoeren" }).click();

  const results = page.getByRole("heading", { name: "Rijresultaten" }).locator("xpath=ancestor::section[1]");
  await expect(results).toContainText("validated");
  await expect(results).toContainText("userNotResolved");
  await expect(results).toContainText("license.inheritedOnly");
  await expect(page.getByText("3", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("1", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("2", { exact: true }).first()).toBeVisible();
  await expect(page.getByRole("heading", { name: "3. Bevestig bevroren targetset" })).toBeVisible();
});

async function ensureLicenseInventory(page: Page) {
  await page.goto("/licensing");
  await expect(page.getByRole("heading", { name: "Licenties en serviceplannen" })).toBeVisible();
  if (await page.getByRole("row").filter({ hasText: "MCOP_M365_E3" }).count() === 0) {
    await page.getByRole("button", { name: "Volledige sync" }).click();
    await expect(page.getByRole("row").filter({ hasText: "MCOP_M365_E3" })).toBeVisible({ timeout: 20_000 });
  }
}

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill("M4 browser acceptance");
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
