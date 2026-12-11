import { expect, test } from "@playwright/test";

test("VISUAL-DEMO-READONLY: muterende beheeracties zijn zichtbaar geblokkeerd", async ({ page }) => {
  test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "De first-runstack heeft geen gastdemo.");
  await page.goto("/login");
  const demo = page.getByRole("button", { name: "Verken de demo-omgeving" });
  if (process.env.MCOP_ENABLE_DEMO !== "true") {
    test.skip(true, "Demo is niet ingeschakeld voor deze teststack.");
  }
  await expect(demo).toBeVisible();
  await demo.click();
  await expect(page).toHaveURL("/");
  await expect(page.getByText("Demo-omgeving", { exact: true }).first()).toBeVisible();

  const setupStatus = await page.request.get("/api/v1/setup/status");
  expect(setupStatus.ok()).toBe(true);
  const setupPayload = await setupStatus.json() as Record<string, unknown>;
  await page.route("**/api/v1/setup/status", async (route) => {
    await route.fulfill({
      contentType: "application/json",
      json: { ...setupPayload, state: "notBootstrapped", nextStep: "bootstrap-admin" },
      status: 200,
    });
  });
  await page.reload();
  await expect(page.getByText("Demo-omgeving", { exact: true }).first()).toBeVisible();
  await expect(page.getByRole("heading", { name: "Installatie vereist aandacht" })).toHaveCount(0);
  await page.unroute("**/api/v1/setup/status");

  const users = await page.request.get("/api/v1/users?page=1&pageSize=1");
  expect(users.ok()).toBe(true);
  const userPayload = await users.json() as { page: { count: number } };
  expect(userPayload.page.count).toBeGreaterThanOrEqual(480);

  const session = await page.request.get("/api/v1/session");
  expect(session.ok()).toBe(true);
  const csrfToken = session.headers()["x-csrf-token"];
  expect(csrfToken).toBeTruthy();
  const forbiddenMutation = await page.request.post(
    "/api/v1/providers/graph/disconnect",
    { headers: { "X-CSRF-Token": csrfToken } },
  );
  expect(forbiddenMutation.status()).toBe(403);
  const mutationProblem = await forbiddenMutation.json() as { code: string };
  expect(mutationProblem.code).toBe("demo.readOnly");

  await page.goto("/settings/protected-objects");
  await expect(page.getByRole("heading", { name: "Beschermde objecten" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Regel toevoegen" })).toBeDisabled();
  for (const remove of await page.getByRole("button", { name: "Verwijderen" }).all()) {
    await expect(remove).toBeDisabled();
  }

  await page.goto("/operations/workflows");
  await expect(page.getByText("Alleen bekijken in de gastdemo", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Workflow starten" })).toHaveCount(0);

  await page.goto("/operations");
  await expect(page.getByText("Alleen bekijken in de gastdemo", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Window vastleggen" })).toBeDisabled();
  await expect(page.getByRole("button", { name: "Schedule bevestigen" })).toBeDisabled();

  await page.goto("/security/operations");
  await expect(page.getByText("Alleen bekijken in de gastdemo", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Incident registreren" })).toBeDisabled();

  await page.goto("/intelligence");
  await expect(page.getByText("Alleen bekijken in de gastdemo", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Zoekplan maken" })).toBeDisabled();

  await page.goto("/settings/tenants");
  await expect(page.getByText("Tenantprofielen blijven ongewijzigd in de gastdemo", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Profiel opslaan" })).toBeDisabled();
});
