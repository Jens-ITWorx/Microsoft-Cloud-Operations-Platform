import AxeBuilder from "@axe-core/playwright";
import { expect, type Page, test } from "@playwright/test";

const northwindTenantId = "a2c25f6c-28f4-430e-9b2d-ef354cde9eee";
const fabrikamTenantId = "1dfbe581-f21a-4c23-b545-140558c6af3e";

async function switchToNorthwind(page: Page) {
  const session = await page.request.get("/api/v1/session");
  if (!session.ok()) return;
  const csrf = session.headers()["x-csrf-token"];
  if (!csrf) return;
  await page.request.post("/api/v1/tenancy/switch", {
    data: { tenantId: northwindTenantId },
    headers: { "X-CSRF-Token": csrf },
  });
}

test.beforeEach(async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  page.on("console", (message) => {
    if (message.type() === "error") errors.push(message.text());
  });
  (page as Page & { browserErrors?: string[] }).browserErrors = errors;
  await switchToNorthwind(page);
});

test.afterEach(async ({ page }) => {
  await switchToNorthwind(page);
  expect((page as Page & { browserErrors?: string[] }).browserErrors ?? []).toEqual([]);
});

test("tenantportfolio vergelijkt aggregaten, wisselt persistent en toont Hybrid AD read-only", async ({ page }) => {
  await page.goto("/settings/tenants");
  await expect(page.getByRole("heading", { name: "Tenantportfolio en uitvoeringszones" })).toBeVisible();
  await expect(page.getByText("ITWorx.tech Demo", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("Fabrikam Customer Lab · Demo", { exact: true }).first()).toBeVisible();
  const delegatedTenantCard = page
    .getByRole("region", { name: "Tenantportfolio" })
    .getByRole("heading", { name: "Fabrikam Customer Lab · Demo", exact: true })
    .locator("xpath=ancestor::section[1]");
  await expect(delegatedTenantCard.getByText("GDAP", { exact: true })).toBeVisible();
  await expect(page.getByText("tokens zijn nooit tussen clouds herbruikbaar", { exact: false })).toBeVisible();

  await page.getByRole("button", { name: "Vergelijk aggregaten" }).click();
  const comparison = page.getByRole("table").first();
  await expect(comparison).toContainText("ITWorx.tech Demo");
  await expect(comparison).toContainText("Fabrikam Customer Lab · Demo");

  await page.getByLabel("Actieve tenant", { exact: true }).selectOption(fabrikamTenantId);
  await expect(page).toHaveURL("/");
  await expect(page.getByLabel("Actieve tenant", { exact: true })).toHaveValue(/.+/);
  await expect(page.getByLabel("Actieve tenant", { exact: true }).locator("option:checked")).toContainText("Fabrikam Customer Lab · Demo");

  await page.goto("/settings/tenants");
  await expect(page.getByText("Actieve tenant", { exact: true }).last()).toBeVisible();
  await expect(page.getByText("corp.fabrikam.local", { exact: true }).first()).toBeVisible();
  await expect(page.getByText("FAB-LT-001", { exact: true })).toBeVisible();
  await expect(page.getByText("geen Domain Admin-geheim, AD-wijziging of overdracht van de gezaghebbende bron", { exact: false })).toBeVisible();

  const hybridSync = page.getByRole("button", { name: "Alleen-lezen synchroniseren" });
  await expect(hybridSync).toBeDisabled();
  await expect(page.getByText("Voor synchronisatie is een actieve hybrid/execute-grant voor de tenantresource vereist.")).toBeVisible();

  const accessibility = await new AxeBuilder({ page })
    .disableRules(["color-contrast"])
    .analyze();
  expect(accessibility.violations).toEqual([]);
});

test("tenantwissel bewaart geen tokens of tenantpayloads in browserstorage", async ({ page }) => {
  await page.goto("/settings/tenants");
  await page.getByLabel("Actieve tenant", { exact: true }).selectOption(fabrikamTenantId);
  await expect(page).toHaveURL("/");

  const exposure = await page.evaluate(() => ({
    local: Object.entries(localStorage),
    session: Object.entries(sessionStorage).filter(
      ([key]) => !key.startsWith("__next_debug_channel:"),
    ),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  const serialized = JSON.stringify(exposure).toLowerCase();
  expect(serialized).not.toContain("token");
  expect(serialized).not.toContain("fabrikam");
  expect(serialized).not.toContain("northwind");
});

test("platformbeheerder wijzigt tenantnaam en lifecycleomgeving geaudit via het profiel", async ({ page }) => {
  const initialResponse = await page.request.get("/api/v1/tenancy");
  expect(initialResponse.ok()).toBeTruthy();
  const initialOverview = await initialResponse.json() as {
    tenants: Array<{
      tenantId: string;
      displayName: string;
      environment: "development" | "test" | "acceptance" | "sandbox" | "production";
      profileVersion: number;
      active: boolean;
    }>;
  };
  const initial = initialOverview.tenants.find((tenant) => tenant.active);
  expect(initial).toBeTruthy();

  try {
    await page.goto("/settings/tenants");
    await page.getByLabel("Weergavenaam").fill("ITWorx.tech Demo · beheerproef");
    await page.getByLabel("Lifecycleomgeving").selectOption("acceptance");
    await page.getByLabel("Reden voor wijziging").fill("Browseracceptatie voor gecontroleerd tenantprofielbeheer.");
    await page.getByRole("button", { name: "Profiel opslaan" }).click();
    await expect(page.getByText("Profiel geaudit bijgewerkt.")).toBeVisible();
    await expect(page.getByLabel("Weergavenaam")).toHaveValue("ITWorx.tech Demo · beheerproef");
    await expect(page.getByLabel("Lifecycleomgeving")).toHaveValue("acceptance");
    await expect(page.getByLabel("Lifecycleomgeving").locator("option:checked")).toHaveText("Acceptatie");
  } finally {
    const session = await page.request.get("/api/v1/session");
    const csrf = session.headers()["x-csrf-token"];
    const currentResponse = await page.request.get("/api/v1/tenancy");
    const current = (await currentResponse.json() as typeof initialOverview).tenants.find((tenant) => tenant.active);
    if (initial && current && csrf
        && (current.displayName !== initial.displayName || current.environment !== initial.environment)) {
      const restored = await page.request.put("/api/v1/tenancy/profile", {
        data: {
          displayName: initial.displayName,
          environment: initial.environment,
          expectedVersion: current.profileVersion,
          reason: "Herstel de fictieve browsertestfixture na profielacceptatie.",
        },
        headers: { "X-CSRF-Token": csrf },
      });
      expect(restored.ok()).toBeTruthy();
    }
  }
});
