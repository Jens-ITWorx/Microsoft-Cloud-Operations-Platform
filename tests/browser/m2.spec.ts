import { expect, type Page, test } from "@playwright/test";

function providerCard(page: Page, name: string) {
  return page.getByRole("heading", { name, exact: true }).locator("xpath=ancestor::section[1]");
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

test("M2 provider registry and capability diagnostics are server-explained", async ({ page }) => {
  await page.goto("/settings/providers");
  await expect(page.getByRole("heading", { name: "Providers en mogelijkheden" })).toBeVisible();

  await expect(page.getByLabel("Actieve tenant", { exact: true }).locator("option:checked")).toContainText("ITWorx.tech Demo");
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) !== "read-only") {
    await mode.selectOption("read-only");
    await Promise.all([
      page.waitForResponse((response) => response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
      page.getByRole("button", { name: "Toepassen" }).click(),
    ]);
    await expect(mode).toHaveValue("read-only");
    await page.reload();
  }

  await expect(providerCard(page, "Mockprovider")).toContainText("Verbonden");
  await expect(providerCard(page, "Microsoft Graph")).toContainText("Verbonden");
  const exchange = providerCard(page, "Exchange Online");
  await expect(exchange).toContainText(/Niet gekoppeld|Verbonden|Verminderd|Uitgeschakeld/);
  if (await exchange.getByText("Verbonden", { exact: true }).isVisible()) {
    await expect(exchange.getByRole("button", { name: "Verbinding verbreken" })).toBeVisible();
  } else {
    await expect(exchange.getByRole("button", { name: /^(Verbinden|Opnieuw verbinden)$/ }).first()).toBeVisible();
  }
  // Providerverbindingen zijn persistent en eerdere roadmaptests mogen Azure al
  // verbonden hebben; de registry moet elke genormaliseerde lifecycle-state
  // correct blijven tonen.
  await expect(providerCard(page, "Azure")).toContainText(
    /Niet gekoppeld|Verbonden|Verminderd|Uitgeschakeld/,
  );

  await page.getByText("Mogelijkheden en technische verklaringen", { exact: false }).click();
  const capabilitySearch = page.getByPlaceholder("Zoek code, provider of verklaring");
  await capabilitySearch.fill("user.read");
  const readCapability = page.getByRole("row").filter({ has: page.getByRole("rowheader", { name: "user.read", exact: true }) });
  await expect(readCapability).toContainText("Beschikbaar");
  await expect(readCapability).toContainText("Alle vereiste provider-, permission-, rol-, licentie- en modevoorwaarden zijn aanwezig.");

  await capabilitySearch.fill("user.disable");
  const writeCapability = page.getByRole("row").filter({ has: page.getByRole("rowheader", { name: "user.disable", exact: true }) });
  await expect(writeCapability).toContainText("Alleen lezen");
  await expect(writeCapability).toContainText("modeReadOnly");
  await capabilitySearch.fill("azure.vm.operate");
  const azureCapability = page.getByRole("row").filter({ has: page.getByRole("rowheader", { name: "azure.vm.operate", exact: true }) });
  await expect(azureCapability).toContainText(/Niet beschikbaar|Alleen lezen/);
  await expect(azureCapability).toContainText(/providerNotConfigured|providerUnavailable|modeReadOnly/);

  await capabilitySearch.fill("user.disable");
  await expect(page.getByText(/1 van \d+ mogelijkheden/)).toBeVisible();
  await expect(writeCapability).toBeVisible();
  await expect(readCapability).toHaveCount(0);
  await page.getByRole("combobox", { name: "Filter op status" }).selectOption("readOnly");
  await expect(writeCapability).toBeVisible();

  await page.getByText("Gereedheid voor wijzigingen", { exact: false }).click();
  const readiness = page.getByText("Gereedheid voor wijzigingen", { exact: false }).locator("xpath=ancestor::details[1]");
  await expect(readiness).toContainText("mock");
  await expect(readiness).toContainText("mode read-only");
  await expect(readiness).toContainText("0 exacte targets");
  await expect(readiness).toContainText("Een prefix of geldige providerlogin is nooit voldoende.");
});

test("M2 Graph disconnect and delegated mock reconnect complete without browser token storage", async ({ page }) => {
  await page.goto("/settings/providers");
  let graph = providerCard(page, "Microsoft Graph");
  await expect(graph).toContainText("Verbonden");

  await graph.getByRole("button", { name: "Verbinding verbreken" }).click();
  await expect(graph).toContainText("Uitgeschakeld");
  await expect(graph.getByRole("button", { name: "Verbinden" })).toBeVisible();

  await graph.getByRole("button", { name: "Verbinden" }).click();
  await expect(page).toHaveURL(/\/settings\/providers$/);
  graph = providerCard(page, "Microsoft Graph");
  await expect(graph).toContainText("Verbonden");

  const browserStorage = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(browserStorage.local).toEqual([]);
  expect(browserStorage.session).toEqual([]);
  expect(browserStorage.body).not.toContain("access_token");
  expect(browserStorage.body).not.toContain("refresh_token");
  expect(browserStorage.body).not.toContain("mock-success");
});

test("Controlled pilot provider buttons request read-only capability groups", async ({ page }) => {
  await page.goto("/settings/providers");
  const cases = [
    {
      provider: "Microsoft Graph",
      code: "graph",
      groups: [
        "identity-read",
        "identity-governance-read",
        "licensing-read",
        "collaboration-read",
        "devices-read",
        "security-operations-read",
      ],
    },
    {
      provider: "Exchange Online",
      code: "exchange",
      groups: ["mailbox-read", "collaboration-read"],
    },
    {
      provider: "Azure",
      code: "azure",
      groups: ["resource-read"],
    },
  ] as const;

  for (const item of cases) {
    let card = providerCard(page, item.provider);
    if (await card.getByText("Verbonden", { exact: true }).isVisible()) {
      await card.getByRole("button", { name: "Verbinding verbreken" }).click();
      await expect(card).toContainText("Uitgeschakeld");
    }

    const requestPromise = page.waitForRequest((request) =>
      request.method() === "POST"
      && request.url().endsWith(`/api/v1/providers/${item.code}/connect`));
    await card.getByRole("button", { name: "Verbinden" }).click();
    const request = await requestPromise;
    expect(request.postDataJSON()).toMatchObject({
      authMode: "delegated",
      requestedCapabilityGroups: item.groups,
    });
    await expect(page).toHaveURL(/\/settings\/providers$/);
    card = providerCard(page, item.provider);
    await expect(card.getByText("Verbonden", { exact: true })).toBeVisible();
  }
});

test("M2 full inventory run reaches persisted success with counts and freshness", async ({ page }) => {
  await page.goto("/settings/providers");
  await page.getByText("Inventaris vernieuwen", { exact: true }).click();
  await page.getByRole("combobox", { name: "Provider" }).selectOption("graph");
  await page.getByRole("combobox", { name: "Syncmodus" }).selectOption("full");
  await page.getByRole("button", { name: "Inventory starten" }).click();

  const run = page.getByRole("region", { name: "Inventory-runstatus" });
  await expect(run).toContainText("Geslaagd", { timeout: 20_000 });
  await expect(run).toContainText("graph · full");
  await expect(run).toContainText("recent");
  await expect(run).toContainText(/upserted\s+[1-9]/);
  await expect(providerCard(page, "Microsoft Graph")).not.toContainText("Nog niet beschikbaar");
});
