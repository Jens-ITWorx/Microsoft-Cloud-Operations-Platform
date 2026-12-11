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

test("M3 user and group lists preserve filter, tab and back-navigation context", async ({ page }) => {
  await page.goto("/people/groups?q=Modern%20Workplace&groupKind=microsoft365&sort=name");
  await expect(page.getByRole("heading", { name: "Groepen" })).toBeVisible();
  await expect(page.getByLabel("Actieve tenant", { exact: true }).locator("option:checked")).toContainText("ITWorx.tech Demo");
  await expect(page.getByRole("button", { name: /Providertoestand/ })).toBeVisible();
  await expect(page.getByRole("row").filter({ hasText: "Modern Workplace" })).toBeVisible();
  await page.getByRole("link", { name: "Open Modern Workplace" }).click();

  await expect(page.getByRole("heading", { name: "Modern Workplace" })).toBeVisible();
  await expect(page.getByText(/gedeeltelijke of onbekende dekking/i)).toBeVisible();
  const tabNames = ["Overzicht", "Toegang", "Configuratie", "Relaties", "Activiteit", "Findings", "Wijzigingen", "Notities"];
  for (const tab of tabNames) await expect(page.getByRole("tab", { name: tab })).toBeVisible();
  await page.getByRole("tab", { name: "Relaties" }).click();
  await expect(page).toHaveURL(/tab=relationships/);
  await expect(page.getByRole("table")).toContainText("Direct");
  await expect(page.getByRole("table")).toContainText("partial");
  await page.getByRole("link", { name: "Terug naar lijst" }).click();
  await expect.poll(() => {
    const url = new URL(page.url());
    return [url.pathname, url.searchParams.get("q"), url.searchParams.get("groupKind")];
  }).toEqual(["/people/groups", "Modern Workplace", "microsoft365"]);

  await page.goto("/people/groups?q=Nested%20Access%20Portfolio");
  await page.getByRole("link", { name: "Open Nested Access Portfolio" }).click();
  await page.getByRole("tab", { name: "Relaties" }).click();
  await expect(page.getByRole("table")).toContainText("Direct");
  await expect(page.getByRole("table")).toContainText("Transitief");
});

test("M3 group membership add and strong-confirmed remove run end to end", async ({ page }) => {
  await setChangeMode(page);
  await page.goto("/people/groups?q=Cloud%20Operations");
  await page.getByRole("link", { name: "Open Cloud Operations" }).click();
  const actions = page.getByRole("region", { name: "Beschikbare acties" });
  await expect(actions.getByText("Beschikbaar", { exact: true })).toBeVisible();
  await actions.getByRole("searchbox", { name: "Gebruiker zoeken" }).fill("Mila Jansen");
  await actions.getByRole("button", { name: "Zoeken", exact: true }).click();
  await expect(actions.getByText(/gebruikers beschikbaar voor “Mila Jansen”/)).toBeVisible();
  await actions.getByRole("combobox", { name: "Lid", exact: true }).selectOption({ label: "Mila Jansen — mila.jansen@northwind.example" });
  await actions.getByRole("textbox", { name: "Reden voor geselecteerde actie", exact: true }).fill("Goedgekeurde browsertoegang voor M3");
  await actions.getByRole("button", { name: "Preview maken" }).click();
  await expect(actions.getByRole("region", { name: "Actiepreview" })).toContainText("ready");
  await actions.getByRole("combobox", { name: "Lid", exact: true }).selectOption("");
  await expect(actions.getByRole("region", { name: "Actiepreview" })).toHaveCount(0);
  await actions.getByRole("combobox", { name: "Lid", exact: true }).selectOption({ label: "Mila Jansen — mila.jansen@northwind.example" });
  await actions.getByRole("button", { name: "Preview maken" }).click();
  await expect(actions.getByRole("region", { name: "Actiepreview" })).toContainText("ready");
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 15_000 });

  await actions.getByRole("combobox", { name: "Actie", exact: true }).selectOption("ACT-GROUP-002");
  await actions.getByRole("combobox", { name: "Lid", exact: true }).selectOption({ label: "Mila Jansen — mila.jansen@northwind.example" });
  await actions.getByRole("textbox", { name: "Reden voor geselecteerde actie", exact: true }).fill("Goedgekeurde browserintrekking voor M3");
  await actions.getByRole("button", { name: "Preview maken" }).click();
  await expect(actions.getByText(/Mogelijke indirecte toegangs- en licentie-impact/)).toBeVisible();
  await actions.getByLabel(/Typ exact: Cloud Operations/).fill("Cloud Operations");
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 15_000 });
});

test("M3 profile update and eventual session revoke remain user-facing and secret-free", async ({ page }) => {
  await setChangeMode(page);
  await page.goto("/people/users?q=Mila%20Jansen");
  await page.getByRole("link", { name: "Open Mila Jansen", exact: true }).click();
  const actions = page.getByRole("region", { name: "Beschikbare acties" });
  await actions.getByRole("combobox", { name: "Actie", exact: true }).selectOption("ACT-USER-004");
  await actions.getByRole("textbox", { name: "Reden voor geselecteerde actie", exact: true }).fill("Goedgekeurde gebruikslocatiecorrectie");
  await actions.getByRole("textbox", { name: "Gebruikslocatie", exact: true }).fill("NL");
  await actions.getByRole("button", { name: "Preview maken" }).click();
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("Geslaagd", { exact: true })).toBeVisible({ timeout: 15_000 });

  await actions.getByRole("combobox", { name: "Actie", exact: true }).selectOption("ACT-USER-003");
  await actions.getByRole("textbox", { name: "Reden voor geselecteerde actie", exact: true }).fill("Goedgekeurde beveiligingsintrekking");
  await actions.getByRole("button", { name: "Preview maken" }).click();
  await expect(actions.getByText(/eventual/i)).toBeVisible();
  await actions.getByRole("button", { name: "Bevestigen en uitvoeren" }).click();
  await expect(actions.getByText("pendingExternal", { exact: true })).toBeVisible({ timeout: 15_000 });

  const storageAndBody = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(storageAndBody.local).toEqual([]);
  expect(storageAndBody.session).toEqual([]);
  expect(storageAndBody.body).not.toContain("access_token");
  expect(storageAndBody.body).not.toContain("refresh_token");
  expect(storageAndBody.body).not.toContain("revokeSignInSessions");
});

async function setChangeMode(page: Page) {
  await page.goto("/");
  const mode = page.getByRole("combobox", { name: "Werkmodus" });
  if ((await mode.inputValue()) !== "change") {
    await mode.selectOption("change");
    await page.getByLabel("Reden voor change").fill("M3 browser acceptance");
    await Promise.all([
      page.waitForResponse((response) =>
        response.url().endsWith("/api/v1/context/mode") && response.status() === 200),
      page.getByRole("button", { name: "Toepassen" }).click(),
    ]);
    await expect(mode).toHaveValue("change");
  }
}
