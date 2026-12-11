import { expect, type Page, test } from "@playwright/test";
import { expectNoSeriousAccessibilityViolations } from "./accessibility";

const viewports = [
  { name: "desktop", width: 1440, height: 1000, route: "/", heading: "Zie wat aandacht vraagt en handel gecontroleerd" },
  { name: "compact", width: 1280, height: 900, route: "/people/users", heading: "Gebruikers" },
  { name: "tablet", width: 1024, height: 900, route: "/settings/providers", heading: "Providers en mogelijkheden" },
  { name: "settings", width: 1440, height: 1000, route: "/settings", heading: "Platformbeheer en instellingen" },
  { name: "mobile", width: 390, height: 844, route: "/operations", heading: "Operationsplatform" },
  { name: "mailboxes", width: 1440, height: 1000, route: "/mailboxes", heading: "Mailboxinventaris" },
  { name: "devices", width: 1440, height: 1000, route: "/devices", heading: "Apparaten, compliance en veilige acties" },
  { name: "azure", width: 1440, height: 1000, route: "/azure", heading: "Azure-resource-inventaris" },
  { name: "azure-governance", width: 1440, height: 1000, route: "/azure/governance", heading: "Governancebewijs, kostenzicht en veilige voorstellen" },
  { name: "security-operations", width: 1440, height: 1000, route: "/security/operations", heading: "Providerhealth, incidentregie en evidence-gebonden containment" },
  { name: "workflows", width: 1440, height: 1000, route: "/operations/workflows", heading: "Persistente workflows" },
  { name: "audit", width: 1440, height: 1000, route: "/audit", heading: "Onveranderbare audit" },
  { name: "intelligence", width: 1440, height: 1000, route: "/intelligence", heading: "Zoek, diagnosticeer en rapporteer met zichtbare evidence" },
  { name: "tenancy", width: 1440, height: 1000, route: "/settings/tenants", heading: "Tenantportfolio en uitvoeringszones" },
] as const;

function browserErrors(page: Page) {
  return (page as Page & { visualBrowserErrors?: string[] }).visualBrowserErrors ?? [];
}

test.beforeEach(async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (error) => errors.push(error.message));
  page.on("console", (message) => { if (message.type() === "error") errors.push(message.text()); });
  (page as Page & { visualBrowserErrors?: string[] }).visualBrowserErrors = errors;
});

test.afterEach(async ({ page }) => {
  expect(browserErrors(page)).toEqual([]);
});

for (const viewport of viewports) {
  test(`VISUAL-${viewport.name}: shell remains readable without page overflow`, async ({ page }, testInfo) => {
    test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige applicatieshell.");
    await page.setViewportSize({ width: viewport.width, height: viewport.height });
    await page.goto(viewport.route);
    await expect(page.getByRole("heading", { name: viewport.heading, exact: true })).toBeVisible();
    await page.waitForLoadState("networkidle");
    const geometry = await page.evaluate(() => ({
      clientWidth: document.documentElement.clientWidth,
      scrollWidth: document.documentElement.scrollWidth,
    }));
    expect(geometry.scrollWidth).toBeLessThanOrEqual(geometry.clientWidth);
    const name = `mcop-${viewport.name}.png`;
    const path = testInfo.outputPath(name);
    await page.screenshot({ path, fullPage: true });
    await testInfo.attach(name, { path, contentType: "image/png" });
  });
}

test("VISUAL-THEME: the primary control toggles directly between visible light and dark themes", async ({ page }, testInfo) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack test het thema afzonderlijk via de setupflow.");
  await page.goto("/");
  const root = page.locator("html");
  await expect(root).toHaveAttribute("data-theme", "system");
  await page.getByRole("button", { name: "Overschakelen naar donker thema" }).click();
  await expect(root).toHaveAttribute("data-theme", "dark");
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(5, 10, 20)");
  await testInfo.attach("mcop-dark.png", { body: await page.screenshot({ fullPage: true }), contentType: "image/png" });
  await page.getByRole("button", { name: "Overschakelen naar licht thema" }).click();
  await expect(root).toHaveAttribute("data-theme", "light");
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(244, 247, 251)");
  await testInfo.attach("mcop-light.png", { body: await page.screenshot({ fullPage: true }), contentType: "image/png" });
});

test("VISUAL-KEYBOARD: command palette traps focus, closes and restores focus", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige applicatieshell.");
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto("/");
  const trigger = page.getByRole("button", { name: /Providertoestand/ });
  await trigger.focus();
  await page.keyboard.press("Control+k");
  const dialog = page.getByRole("dialog", { name: "Globaal zoeken en navigeren" });
  await expect(dialog).toBeVisible();
  const searchInput = page.getByLabel(/Zoek personen, resources, objecten of pagina/);
  await expect(searchInput).toBeFocused();
  await page.keyboard.press("Shift+Tab");
  await expect(dialog.locator(":focus")).toHaveCount(1);
  await page.keyboard.press("Tab");
  await expect(searchInput).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(dialog).toHaveCount(0);
  await expect(trigger).toBeFocused();
});

test("VISUAL-MOBILE: navigation drawer is modal, keyboard-contained and accessible", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige applicatieshell.");
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/");
  const trigger = page.getByRole("button", { name: "Navigatie openen" });
  await trigger.click();
  const dialog = page.getByRole("dialog", { name: "Mobiele navigatie" });
  await expect(dialog).toBeVisible();
  await expect(dialog.locator(":focus")).toHaveCount(1);
  await expectNoSeriousAccessibilityViolations(page);
  await page.keyboard.press("Escape");
  await expect(dialog).toHaveCount(0);
  await expect(trigger).toBeFocused();
});

test("VISUAL-METRICS: data visuals use real operational labels", async ({ page }, testInfo) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft nog geen volledige applicatieshell.");
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Zie wat aandacht vraagt en handel gecontroleerd", exact: true })).toBeVisible();
  await expect(page.getByRole("img", { name: /Providerhealthmix:/ })).toBeVisible();

  await expect(page.getByRole("heading", { name: "Uitvoeringswachtrij" })).toBeVisible();
  await expect(page.getByRole("link", { name: "Jobs bekijken" })).toHaveAttribute("href", "/operations/jobs");
  await page.setViewportSize({ width: 390, height: 844 });
  const metrics = page.getByRole("region", { name: "Operationele kerncijfers" });
  await expect(metrics.getByText(/uitvoeringsprocessen gezond/)).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
  const mobileScreenshot = testInfo.outputPath("mcop-command-center-mobile.png");
  await page.screenshot({ path: mobileScreenshot, fullPage: true });
  await testInfo.attach("mcop-command-center-mobile.png", { path: mobileScreenshot, contentType: "image/png" });
  await page.setViewportSize({ width: 1440, height: 1000 });

  await page.goto("/licensing");
  await expect(page.getByRole("heading", { name: "Licenties en serviceplannen", exact: true })).toBeVisible();
  await expect(page.getByRole("meter", { name: "Totale seatconsumptie" })).toBeVisible();
  await expect(page.getByRole("img", { name: /Assignmentbron:/ })).toBeVisible();

  await page.goto("/settings/providers");
  await expect(page.getByRole("heading", { name: "Providers en mogelijkheden", exact: true })).toBeVisible();
  await expect(page.getByRole("meter", { name: "Beschikbare mogelijkheden" })).toBeVisible();
  await expect(page.getByRole("img", { name: /Capabilityverdeling:/ })).toBeVisible();
});

for (const viewport of [
  { name: "desktop", width: 1440, height: 1000 },
  { name: "mobile", width: 390, height: 844 },
] as const) {
  test(`VISUAL-LOGIN-${viewport.name}: premium auth remains secure and responsive`, async ({ page }, testInfo) => {
    await page.setViewportSize({ width: viewport.width, height: viewport.height });
    await page.goto("/login");
    await expect(page.getByRole("heading", { name: "Beheer uw cloudomgeving met precisie en vertrouwen.", exact: true })).toBeVisible();
    await expect(page.getByRole("heading", { name: "Meld veilig aan bij Cloud Operations", exact: true })).toBeVisible();
    await page.getByText("Lokale recovery", { exact: true }).click();
    await expect(page.getByLabel("E-mailadres", { exact: true })).toBeVisible();
    await expect(page.getByLabel("Recoverywachtwoord", { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Lokaal herstellen en aanmelden", exact: true })).toBeVisible();
    if (viewport.name === "desktop") await expect(page.getByText("Platformauth ≠ Providerauth", { exact: true })).toBeVisible();
    await expect(page.getByText("Inloggen als gast", { exact: true })).toHaveCount(0);
    const securityState = await page.evaluate(() => ({
      clientWidth: document.documentElement.clientWidth,
      scrollWidth: document.documentElement.scrollWidth,
      localStorageKeys: Object.keys(localStorage),
      sessionStorageKeys: Object.keys(sessionStorage),
    }));
    expect(securityState.scrollWidth).toBeLessThanOrEqual(securityState.clientWidth);
    expect(securityState.localStorageKeys).toEqual([]);
    expect(securityState.sessionStorageKeys).toEqual([]);
    await expectNoSeriousAccessibilityViolations(page);
    await testInfo.attach(`mcop-login-${viewport.name}.png`, { body: await page.screenshot({ fullPage: true }), contentType: "image/png" });
  });
}
