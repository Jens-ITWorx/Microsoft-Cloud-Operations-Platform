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

test("Intelligence vereist planreview en toont grounded niet-uitvoerende resultaten", async ({ page }) => {
  await page.goto("/intelligence");

  await expect(page.getByRole("heading", {
    name: "Zoek, diagnosticeer en rapporteer met zichtbare evidence",
  })).toBeVisible();
  await expect(page.getByText("extern model: uit", { exact: true })).toBeVisible();
  await expect(page.getByText("intelligence.search.read", { exact: true })).toBeVisible();

  await page.getByLabel("Zoekvraag").fill("Toon open kritieke findings");
  await page.getByRole("button", { name: "Zoekplan maken" }).click();
  const plan = page.getByTestId("intelligence-search-plan");
  await expect(plan).toContainText("findings");
  await expect(plan).toContainText("critical");
  const execute = page.getByRole("button", { name: "Plan uitvoeren" });
  await expect(execute).toBeDisabled();
  await plan.getByRole("checkbox").check();
  await expect(execute).toBeEnabled();
  await execute.click();

  const result = page.getByTestId("intelligence-result");
  await expect(result).toContainText("search");
  await expect(result).toContainText("onzekerheid");
  await expect(result).toContainText("nooit automatisch uitgevoerd");
  await expect(result).toContainText(/Geen expliciete evidence gaps|Evidence gaps/);

  await page.getByRole("button", { name: "Samenvatting maken" }).click();
  await expect(result).toContainText("summary");

  await page.getByLabel("Scenario").selectOption("graph-token");
  await page.getByRole("button", { name: "Diagnostiek uitvoeren" }).click();
  await expect(result).toContainText("diagnostic");
  await expect(result).toContainText("Graph-sessie");

  await page.getByRole("button", { name: "Rapport genereren" }).click();
  await expect(result).toContainText("report");
  await expect(result).toContainText("Tenant operations brief");
});

test("Intelligence bewaart geen browsersecrets en blokkeert secretachtig promptmateriaal", async ({ page }) => {
  await page.goto("/intelligence");
  await page.getByLabel("Zoekvraag").fill("access_token=fictional-browser-token");
  await page.getByRole("button", { name: "Zoekplan maken" }).click();

  await expect(page.getByRole("alert").filter({
    hasText: "Zoekvraag ongeldig",
  })).toContainText("token");
  await expect(page.getByTestId("intelligence-search-plan")).toHaveCount(0);
  (page as Page & { browserErrors?: string[] }).browserErrors = [];

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter(
      (key) => !key.startsWith("__next_debug_channel:"),
    ),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  const storage = JSON.stringify(exposure).toLowerCase();
  expect(storage).not.toContain("fictional-browser-token");
});
