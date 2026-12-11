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

test("Azure Governance en FinOps verzamelt tien onafhankelijke read-first collecties", async ({ page }) => {
  await ensureAzureConnected(page);
  await page.goto("/azure/governance");

  await expect(page.getByRole("heading", { name: "Governancebewijs, kostenzicht en veilige voorstellen" })).toBeVisible();
  await expect(page.getByText("Azure Resource Manager, Resource Graph en Cost Management", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Alle collecties vernieuwen" }).click();

  for (const name of [
    "RBAC assignments",
    "Azure Policy",
    "Resource locks",
    "Networking exposure",
    "Azure Advisor",
    "Backup readiness",
    "Resource hygiene",
    "Budgets",
    "Cost attribution",
    "Optimization proposals",
  ]) {
    await expect(collection(page, name)).toContainText("2 objecten", { timeout: 20_000 });
  }

  await collection(page, "Optimization proposals").click();
  await expect(page.getByText("Review vm-prod-01 resize", { exact: true })).toBeVisible();
  await expect(page.getByText("evidenceOnly", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("nee", { exact: true }).first()).toBeVisible();
  await expect(page.getByText(/azure-finops-optimization.*succeeded/).first()).toBeVisible({ timeout: 20_000 });

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter((key) => !key.startsWith("__next_debug_channel:")),
    html: document.documentElement.innerHTML.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  expect(exposure.html).not.toContain("access_token");
  expect(exposure.html).not.toContain("refresh_token");
  expect(exposure.html).not.toContain("client_secret");
  expect(exposure.html).not.toContain("contactemails");
});

test("Azure Governance vernieuwt één allowlisted collectie en toont exacte capability-evidence", async ({ page }) => {
  await ensureAzureConnected(page);
  await page.goto("/azure/governance");
  await collection(page, "Budgets").click();
  await page.getByRole("button", { name: "Collectie vernieuwen" }).click();

  await expect(collection(page, "Budgets")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(page.getByText(/azure\.budgets\.read/)).toBeVisible();
  await expect(page.getByText(/Microsoft\.Consumption\/budgets\/read/)).toBeVisible();
  await expect(page.getByText(/azure-finops-budgets.*succeeded/).first()).toBeVisible({ timeout: 20_000 });
  await expect(page.getByText("production-monthly", { exact: true })).toBeVisible();
  await expect(page.getByText("forecastExceeded", { exact: true })).toBeVisible();
});

async function ensureAzureConnected(page: Page) {
  await page.goto("/settings/providers");
  let azure = page.getByRole("heading", { name: "Azure", exact: true })
    .locator("xpath=ancestor::section[1]");
  await expect(azure).toContainText(/Verbonden|Uitgeschakeld|Verminderd|Niet gekoppeld/);
  if (!(await azure.getByText("Verbonden", { exact: true }).isVisible())) {
    await azure.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/i }).click();
    await expect(page).toHaveURL(/\/settings\/providers$/);
    azure = page.getByRole("heading", { name: "Azure", exact: true })
      .locator("xpath=ancestor::section[1]");
    await expect(azure.getByText("Verbonden", { exact: true })).toBeVisible();
  }
}
