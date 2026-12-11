import { expect, test } from "@playwright/test";
import { expectNoSeriousAccessibilityViolations } from "./accessibility";

const releaseCriticalRoutes = [
  ["/", "Zie wat aandacht vraagt en handel gecontroleerd"],
  ["/people/users", "Gebruikers"],
  ["/settings/providers", "Providers en mogelijkheden"],
  ["/operations/workflows", "Persistente workflows"],
  ["/operations", "Operationsplatform"],
  ["/security/governance", "Privilege, toegang en applicatierisico"],
  ["/collaboration", "Samenwerking, berichten en domeingezondheid"],
  ["/devices", "Apparaten, compliance en veilige acties"],
  ["/azure/governance", "Governancebewijs, kostenzicht en veilige voorstellen"],
  ["/security/operations", "Providerhealth, incidentregie en evidence-gebonden containment"],
  ["/configuration/recovery", "Versleutelde baselines, verklaarbare drift en gecontroleerd herstel"],
  ["/intelligence", "Zoek, diagnosticeer en rapporteer met zichtbare evidence"],
  ["/security/findings", "Verklaarbare tenanthealth"],
  ["/audit", "Onveranderbare audit"],
] as const;

for (const [route, heading] of releaseCriticalRoutes) {
  test(`release-critical route ${route} has no serious automated WCAG 2.1 A/AA findings`, async ({ page }) => {
    test.setTimeout(180_000);
    test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige inventariscontext.");
    await page.goto(route);
    await expect(page.getByRole("heading", { name: heading, exact: true })).toBeVisible();
    await expectNoSeriousAccessibilityViolations(page);
  });
}

test("AT-A11Y-001: keyboard completes search, object, preview and cancel without a write", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige inventariscontext.");

  await page.goto("/");
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) !== "planning") {
    await mode.selectOption("planning");
    await page.getByRole("button", { name: "Toepassen" }).focus();
    await Promise.all([
      page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
      page.keyboard.press("Enter"),
    ]);
    await expect(mode).toHaveValue("planning");
  }

  await page.keyboard.press("Control+K");
  const search = page.getByRole("dialog", { name: "Globaal zoeken en navigeren" }).getByRole("combobox");
  await expect(search).toBeFocused();
  await page.keyboard.type("Mila Jansen");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/search\?q=Mila%20Jansen/);

  const result = page.getByRole("link", { name: "Open Mila Jansen", exact: true });
  await result.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("heading", { name: "Mila Jansen", exact: true })).toBeVisible();

  await page.getByRole("textbox", { name: "Reden", exact: true }).fill("Toegankelijke preview zonder uitvoering");
  const previewStartedAt = Date.now();
  await page.getByRole("button", { name: "Live preview maken" }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("region", { name: "Actiepreview" })).toBeVisible();
  expect(Date.now() - previewStartedAt).toBeLessThan(5_000);

  await page.getByRole("button", { name: "Preview annuleren", exact: true }).first().focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("region", { name: "Actiepreview" })).toHaveCount(0);
  await expectNoSeriousAccessibilityViolations(page);
});

test("NFR-PERF-001: objectpagina toont betekenisvolle inhoud binnen 2,5 seconden op de lokale LAN-route", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige inventariscontext.");

  await page.goto("/search?q=Mila%20Jansen");
  const objectHref = await page
    .getByRole("link", { name: "Open Mila Jansen", exact: true })
    .getAttribute("href");
  expect(objectHref).toBeTruthy();

  const startedAt = Date.now();
  await page.goto(objectHref!);
  await expect(page.getByRole("heading", { name: "Mila Jansen", exact: true })).toBeVisible();
  expect(Date.now() - startedAt).toBeLessThan(2_500);
});
