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

test("Devices verzamelt zes metadata-slices en voert alleen getypeerde eventual actions uit", async ({ page }) => {
  await page.goto("/devices");
  await ensureChangeMode(page);
  await page.goto("/devices");

  await expect(page.getByRole("heading", { name: "Apparaten, compliance en veilige acties" })).toBeVisible();
  await expect(page.getByText("Microsoft Graph + Intune", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Alle collecties vernieuwen" }).click();

  await expect(collection(page, "Managed devices, compliance en encryptie")).toContainText("2 objecten", { timeout: 20_000 });
  await expect(collection(page, "Entra device registrations")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(collection(page, "Windows Autopilot")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(collection(page, "Compliance policies")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(collection(page, "Configuration profiles")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(collection(page, "Managed applications")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(page.getByText(/devices-managed.*succeeded/).first()).toBeVisible({ timeout: 20_000 });

  const device = page.locator("article").filter({ hasText: "NW-LAPTOP-001" });
  await expect(device).toContainText("compliant");
  await expect(device).toContainText("Windows");
  await device.getByRole("button", { name: "Veilige acties openen" }).click();
  await device.getByText("Veilige remote action", { exact: true }).click();
  await expect(device.getByText("Beschikbaar", { exact: true })).toBeVisible();

  await device.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurde browsercontrole van devicebeleid");
  await device.getByRole("button", { name: "Impact previewen" }).click();
  const syncPreview = device.getByRole("region", { name: "Device action preview" });
  await expect(syncPreview).toContainText("ready");
  await expect(syncPreview).toContainText(/eventual/i);
  await syncPreview.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(device.getByText("pendingExternal", { exact: true })).toBeVisible({ timeout: 20_000 });

  await device.getByRole("combobox", { name: "Actie" }).selectOption("ACT-DEVICE-002");
  await device.getByRole("textbox", { name: "Reden" }).fill("Goedgekeurd herstel na vastgelopen beheeragent");
  await device.getByRole("button", { name: "Impact previewen" }).click();
  const restartPreview = device.getByRole("region", { name: "Device action preview" });
  await expect(restartPreview).toContainText("ready");
  const confirmation = restartPreview.getByLabel("Typ exact: NW-LAPTOP-001");
  await confirmation.fill("VERKEERD DEVICE");
  await expect(restartPreview.getByRole("button", { name: "Bevestigen en uitvoeren" })).toBeDisabled();
  await confirmation.fill("NW-LAPTOP-001");
  await restartPreview.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(device.getByText("pendingExternal", { exact: true })).toBeVisible({ timeout: 20_000 });

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage).filter((key) => !key.startsWith("__next_debug_channel:")),
    html: document.documentElement.innerHTML.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session).toEqual([]);
  expect(exposure.html).not.toContain("access_token");
  expect(exposure.html).not.toContain("refresh_token");
  expect(exposure.html).not.toContain("recoverykeyvalue");
  expect(exposure.html).not.toContain("fictional-hardware-hash");
  expect(exposure.html).not.toContain("fictional-product-key");
});

test("Devices vernieuwt één allowlisted collectie en toont capability-evidence", async ({ page }) => {
  await page.goto("/devices");
  await collection(page, "Windows Autopilot").click();
  await page.getByRole("button", { name: "Collectie vernieuwen" }).click();

  await expect(collection(page, "Windows Autopilot")).toContainText("1 objecten", { timeout: 20_000 });
  await expect(page.getByText(/intune\.autopilot\.read/)).toBeVisible();
  await expect(page.getByText(/DeviceManagementServiceConfig\.Read\.All/)).toBeVisible();
  await expect(page.getByText(/devices-autopilot.*succeeded/).first()).toBeVisible({ timeout: 20_000 });
  await expect(page.getByText("MOCK-SERIAL-001", { exact: true }).first()).toBeVisible();
});

async function ensureChangeMode(page: Page) {
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) === "change") return;
  await mode.selectOption("change");
  await page.getByRole("textbox", { name: "Reden voor change" }).fill("Devices browser acceptance");
  await Promise.all([
    page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
    page.getByRole("button", { name: "Toepassen" }).click(),
  ]);
  await expect(mode).toHaveValue("change");
}
