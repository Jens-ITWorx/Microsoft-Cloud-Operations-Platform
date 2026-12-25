import { expect, test } from "@playwright/test";
import { expectNoSeriousAccessibilityViolations } from "./accessibility";

test("page responses use unique nonce-bound script policies and reject unsupported methods", async ({ request }) => {
  const first = await request.get("/");
  const second = await request.get("/");
  const firstPolicy = first.headers()["content-security-policy"];
  const secondPolicy = second.headers()["content-security-policy"];

  expect(firstPolicy).toMatch(/script-src 'self' 'nonce-[^']+' 'strict-dynamic'/);
  expect(firstPolicy).not.toMatch(/script-src[^;]*'unsafe-inline'/);
  expect(secondPolicy).toMatch(/script-src 'self' 'nonce-[^']+' 'strict-dynamic'/);
  expect(secondPolicy).not.toBe(firstPolicy);

  const unsupported = await request.put("/", { failOnStatusCode: false });
  expect(unsupported.status()).toBe(405);
  expect(unsupported.headers().allow).toBe("GET, HEAD");
});

test("production shell honors light and dark preferences with a Dutch document language", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack test uitsluitend de setupflow.");

  await page.context().addCookies([{ name: "mcop-theme", value: "system", url: test.info().project.use.baseURL! }]);
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("/");
  await expect(page.locator("html")).toHaveAttribute("lang", "nl");
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(245, 246, 247)");
  await expect(page.locator("body")).toHaveCSS("color", "rgb(19, 34, 44)");

  await page.emulateMedia({ colorScheme: "dark" });
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(10, 16, 22)");
  await expect(page.locator("body")).toHaveCSS("color", "rgb(237, 242, 245)");
});

test("setup status failure is recoverable and never becomes an infinite spinner", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack test uitsluitend de setupflow.");
  await page.route("**/api/v1/setup/status", async (route) => {
    await route.fulfill({
      status: 503,
      contentType: "application/problem+json",
      body: JSON.stringify({
        title: "Configuratiestatus tijdelijk onbereikbaar",
        status: 503,
        code: "setup.statusUnavailable",
        detail: "De databasecontrole kon niet veilig worden voltooid.",
        correlationId: "browser-setup-recovery",
      }),
    });
  });

  await page.goto("/");
  await expect(page.getByText("Configuratiestatus tijdelijk onbereikbaar")).toBeVisible();
  await expect(page.getByRole("button", { name: "Opnieuw proberen" })).toBeVisible();
  await expect(page.getByText("Installatiestatus veilig controleren…")).toHaveCount(0);
  await expectNoSeriousAccessibilityViolations(page);
});

test("branded recovery pages stay Dutch, actionable and accessible", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack test uitsluitend de setupflow.");
  for (const [route, heading, action] of [
    ["/route-die-niet-bestaat", "Deze pagina bestaat niet", "Naar Command Center"],
    ["/forbidden", "Onvoldoende rechten", "Naar Command Center"],
    ["/offline", "Platform tijdelijk niet bereikbaar", "Opnieuw proberen"],
    ["/maintenance", "Gecontroleerd onderhoud actief", "Status opnieuw controleren"],
  ] as const) {
    await page.goto(route);
    await expect(page.getByRole("heading", { name: heading })).toBeVisible();
    await expect(page.getByRole("link", { name: action, exact: true })).toBeVisible();
    await expectNoSeriousAccessibilityViolations(page);
  }
});

test("AT-SETUP-001: first-run is keyboard operable, secret-free and restart-persistent", async ({ page }) => {
  test.setTimeout(180_000);
  test.skip(process.env.MCOP_FIRST_RUN_TEST !== "true", "Draait alleen tegen de geïsoleerde first-runstack.");

  const initialResponse = await page.goto("/");
  expect(initialResponse?.headers()["content-security-policy"]).toContain("frame-ancestors 'none'");
  expect(initialResponse?.headers()["strict-transport-security"]).toBe("max-age=31536000");
  expect(initialResponse?.headers()["x-content-type-options"]).toBe("nosniff");
  await expect(page).toHaveURL(/\/setup$/);
  await expect(page.getByRole("heading", { name: "Configureer een veilige, hervatbare installatie" })).toBeVisible();
  await expectNoSeriousAccessibilityViolations(page);

  await page.getByLabel("Weergavenaam").fill("Browser Release Administrator");
  await page.getByLabel("E-mailadres").fill("browser.release@northwind.example");
  await page.getByLabel("Sterk recoverywachtwoord").fill("Browser-Release!2026A");
  await page.getByRole("button", { name: /Administrator aanmaken/ }).focus();
  await page.keyboard.press("Enter");

  await expect(page.getByRole("heading", { name: "Tenant, omgeving en veilige defaults" })).toBeVisible({ timeout: 45_000 });
  await expectNoSeriousAccessibilityViolations(page);
  await page
    .getByLabel("Publieke URL")
    .fill(process.env.MCOP_WEB_URL ?? "http://localhost:3000");
  await page.getByRole("button", { name: /Tenant en guardrails opslaan/ }).focus();
  await page.keyboard.press("Enter");

  await expect(page.getByRole("heading", { name: "Provider- en capabilitydiagnose" })).toBeVisible();
  await expect(page.getByText("graph", { exact: true })).toBeVisible();
  await expectNoSeriousAccessibilityViolations(page);
  await page.getByRole("button", { name: "Initial sync starten" }).focus();
  await page.keyboard.press("Enter");

  await expect(page.getByRole("heading", { name: "Installatie gereed" })).toBeVisible({ timeout: 90_000 });
  await expectNoSeriousAccessibilityViolations(page);
  const storage = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(storage.local).toEqual([]);
  expect(storage.session).toEqual([]);
  expect(storage.body).not.toContain("access_token");
  expect(storage.body).not.toContain("refresh_token");
  expect(storage.body).not.toContain("browser-release!2026a");

  await page.reload();
  await expect(page.getByRole("heading", { name: "Installatie gereed" })).toBeVisible();

  await page.getByRole("link", { name: /Naar Command Center/ }).click();
  await expect(page.getByRole("heading", { name: "Command Center" })).toBeVisible();
  await page.getByRole("button", { name: "Afmelden" }).click();
  await expect(page.getByRole("heading", { name: "Meld veilig aan bij Cloud Operations" })).toBeVisible();
  await expectNoSeriousAccessibilityViolations(page);

  await page.getByText("Lokale recovery", { exact: true }).click();
  await page.getByLabel("E-mailadres").fill("browser.release@northwind.example");
  await page.getByLabel("Recoverywachtwoord").fill("Browser-Release!2026A");
  await page.getByRole("button", { name: "Lokaal herstellen en aanmelden" }).click();
  await expect(page.getByRole("heading", { name: "Command Center" })).toBeVisible();
  const recoveryStorage = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(recoveryStorage.local).toEqual([]);
  expect(recoveryStorage.session).toEqual([]);
  expect(recoveryStorage.body).not.toContain("browser-release!2026a");
});
