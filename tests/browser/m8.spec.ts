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

test("M8 healthscan exposes explainable findings and no browser secrets", async ({ page }) => {
  await page.goto("/security/findings");

  await expect(page.getByRole("heading", { name: "Verklaarbare tenanthealth" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Healthdimensies" })).toBeVisible();
  await expect(page.getByText("SLA verlopen")).toBeVisible();
  await expect(page.getByText("UnableToVerify", { exact: true })).toBeVisible();
  await expect(page.getByText(/geen remediation of Microsoft-write/)).toBeVisible();
  await page.getByRole("button", { name: "Start healthscan" }).click();

  await expect(page.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 30_000 });
  const table = page.getByRole("table");
  await expect(table).toContainText("FND-IDENTITY-003");
  await expect(table).toContainText("FND-MBX-001");
  await expect(table).toContainText("FND-AZ-001");
  await table.getByRole("link", { name: "Open" }).first().click();

  await expect(page.getByRole("heading", { name: "Evidence" })).toBeVisible();
  await expect(page.getByText("automaticRemediation")).toBeVisible();
  await expect(page.getByText("false", { exact: true }).first()).toBeVisible();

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

test("M8 finding worklist filters UnableToVerify and object tab links evidence", async ({ page }) => {
  await page.goto("/security/findings");
  if ((await page.getByRole("table").count()) === 0) {
    await page.getByRole("button", { name: "Start healthscan" }).click();
    await expect(page.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 30_000 });
  }

  await page.getByLabel("Status").selectOption("unableToVerify");
  const rows = page.getByRole("table").getByRole("row");
  await expect.poll(() => rows.count()).toBeGreaterThan(1);
  await expect(page.getByRole("table")).toContainText("unableToVerify");

  await page.goto("/people/users");
  await page.getByRole("link", { name: /^Open / }).first().click();
  await page.getByRole("tab", { name: "Findings" }).click();
  await expect(page.getByRole("heading", { name: "Actieve findings" })).toBeVisible();
});

test("M8 protected-objectbeheer maakt, audit en verwijdert alleen niet-immutable regels", async ({ page }) => {
  await page.goto("/settings/protected-objects");
  await expect(page.getByRole("heading", { name: "Beschermde objecten" })).toBeVisible();
  await expect(page.getByText(/backend beoordeeld/)).toBeVisible();

  await page.getByRole("textbox", { name: "Zoek een tenantobject" }).fill("Mila Jansen");
  const objectOptions = page.getByRole("listbox", { name: "Gevonden tenantobjecten" }).getByRole("option");
  await expect.poll(async () => objectOptions.count()).toBeGreaterThan(0);
  await objectOptions.first().click();
  await page.getByLabel("Reden", { exact: true }).fill("Bescherm browseracceptatiedoel tijdelijk");
  await page.getByRole("button", { name: "Regel toevoegen" }).click();

  const created = page.getByRole("article").filter({ hasText: "Bescherm browseracceptatiedoel tijdelijk" });
  await expect(created).toBeVisible();
  await created.getByRole("button", { name: "Verwijderen" }).click();
  await expect(created).toHaveCount(0);

  const immutable = page.getByRole("article").filter({ hasText: "immutable" }).first();
  await expect(immutable.getByRole("button", { name: "Verwijderen" })).toBeDisabled();
});
