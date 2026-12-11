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

test("Identity governance verzamelt uitlegbare read-only securitymetadata end-to-end", async ({ page }) => {
  await page.goto("/security/governance");
  await expect(page.getByRole("heading", { name: "Privilege, toegang en applicatierisico" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Provider- en capabilitydiagnose" })).toBeVisible();
  await expect(page.getByText("Graph connected", { exact: true })).toBeVisible();
  await expect(collection(page, "Directoryrollen")).toContainText("Beschikbaar");
  await expect(collection(page, "Authentication methods")).toContainText("Beschikbaar");
  await expect(collection(page, "Conditional Access")).toContainText("Beschikbaar");
  await expect(collection(page, "Credential lifecycle")).toContainText("Beschikbaar");

  await page.getByRole("button", { name: "Alles vernieuwen" }).click();
  await expect(collection(page, "Directoryrollen")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "PIM active en eligible")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Authentication methods")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Conditional Access")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "App registrations en enterprise applications")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Credential lifecycle")).toContainText("1 objecten", { timeout: 20_000 });

  await collection(page, "Authentication methods").click();
  await expect(page.getByRole("heading", { name: "Authentication methods" })).toBeVisible();
  await expect(page.getByText("Legacy Admin", { exact: true })).toBeVisible();
  await expect(page.getByText("isMfaRegistered", { exact: true }).last()).toBeVisible();

  await collection(page, "Conditional Access").click();
  await expect(page.getByText("Require phishing-resistant MFA for admins", { exact: true })).toBeVisible();
  await expect(page.getByText("Block legacy authentication", { exact: true })).toBeVisible();

  await collection(page, "Credential lifecycle").click();
  await expect(page.getByText("Operations Integration — API certificate", { exact: true })).toBeVisible();
  await expect(page.getByText("expiring", { exact: true })).toBeVisible();
  await expect(page.getByText("12", { exact: true })).toBeVisible();

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter((key) => !key.startsWith("__next_debug_channel:")),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  expect(exposure.body).not.toContain("access_token");
  expect(exposure.body).not.toContain("refresh_token");
  expect(exposure.body).not.toContain("secrettext");
});

test("Identity governance start alleen de gekozen allowlisted collectie", async ({ page }) => {
  await page.goto("/security/governance");
  await collection(page, "Access reviews").click();
  await page.getByRole("button", { name: "Collectie vernieuwen" }).click();
  await expect(collection(page, "Access reviews")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(page.getByText("Quarterly guest access review", { exact: true })).toBeVisible();
  await expect(page.getByText("entra-access-reviews · succeeded", { exact: true }).last()).toBeVisible();
});
