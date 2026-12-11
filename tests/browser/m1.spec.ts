import { expect, type Page, test } from "@playwright/test";

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill("Geautomatiseerde M1 browseracceptatie");
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(mode).toHaveValue("change");
}

async function openExactUser(page: Page, query: string, accessibleName: string) {
  await page.goto(`/search?q=${encodeURIComponent(query)}`);
  await expect(page.getByRole("heading", { name: "Zoeken in MCOP" })).toBeVisible();
  await page.getByRole("link", { name: accessibleName, exact: true }).click();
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

test("AT-USER-001 and AT-AUD-001: normal user completes through preview, worker, validation and audit", async ({ page }) => {
  await openExactUser(page, "Mila Jansen", "Open Mila Jansen");
  await expect(page.getByRole("heading", { name: "Mila Jansen", exact: true })).toBeVisible();
  await ensureChangeMode(page);

  await page.getByRole("textbox", { name: "Reden", exact: true }).fill("Bevestigde servicedeskaanvraag M1-E2E");
  await page.getByRole("button", { name: "Live preview maken" }).click();
  const preview = page.getByRole("region", { name: "Actiepreview" });
  await expect(preview).toContainText("ready");
  await expect(preview).toContainText("accountEnabled = false");
  await expect(preview).toContainText("Bestaande sessies worden niet door deze actie ingetrokken");

  await preview.getByRole("button", { name: "Aanmelding blokkeren" }).click();
  const execution = page.getByRole("heading", { name: "Uitvoering en validatie" }).locator("..");
  await expect(execution).toContainText("Geslaagd", { timeout: 20_000 });
  await expect(page.getByText(/live validatie is geslaagd|geen providerwrite nodig/)).toBeVisible();
  const audit = page.getByRole("region", { name: "Audittijdlijn" });
  await expect(audit).toContainText("ActionPreviewCreated");
  await expect(audit).toContainText("ActionConfirmed");
  await expect(audit).toContainText("ActionQueued");
  await expect(audit).toContainText("ActionExecuted");
  await expect(audit).toContainText("ActionValidated");
});

test("AT-USER-002: protected emergency account shows a blocked preview and no execute control", async ({ page }) => {
  await openExactUser(page, "Emergency Access", "Open Emergency Access 01");
  await ensureChangeMode(page);
  await page.getByRole("textbox", { name: "Reden", exact: true }).fill("Protected-objectguardrail controleren");
  await page.getByRole("button", { name: "Live preview maken" }).click();

  const preview = page.getByRole("region", { name: "Actiepreview" });
  await expect(preview).toContainText("blocked");
  await expect(preview).toContainText("Guardrail blokkeert uitvoering");
  await expect(preview).toContainText("protected.object");
  await expect(preview.getByRole("button", { name: "Aanmelding blokkeren" })).toHaveCount(0);
});
