import { expect, test, type Page } from "@playwright/test";

test.skip(process.env.MCOP_FIRST_RUN_TEST === "true", "Vereist een ingerichte mocktenant.");

async function checkGeometry(page: Page) {
  const issues = await page.evaluate(() => {
    const visible = (el: HTMLElement) => el.getClientRects().length > 0;
    const clipped = [...document.querySelectorAll<HTMLElement>("main h1, .workspace-header button, main .section-heading h2")]
      .filter(el => visible(el) && el.scrollWidth > el.clientWidth + 1)
      .map(el => el.textContent);
    const title = document.querySelector<HTMLElement>("main h1");
    return {
      overflow: document.documentElement.scrollWidth > window.innerWidth,
      wrapped: title && title.offsetHeight > parseFloat(getComputedStyle(title).lineHeight) * 1.6,
      clipped,
    };
  });
  expect(issues).toEqual({ overflow: false, wrapped: false, clipped: [] });
}

for (const [width, height] of [[1440, 900], [1280, 720]]) {
  test.describe(`Observatory ${width} × ${height}`, () => {
    test.use({ viewport: { width, height } });

    test("werkruimte, toetsenbord en voorkeuren", async ({ page }, info) => {
      await page.goto("/");
      await expect(page.getByRole("heading", { name: "Aandacht vereist" })).toBeInViewport();
      await expect(page.getByRole("heading", { name: "Uitvoeringswachtrij" })).toBeVisible();
      await expect(page.getByRole("img", { name: /Verbindingen/ })).toBeVisible();
      await expect(page.getByRole("link", { name: "Jobs bekijken" })).toBeVisible();
      await checkGeometry(page);
      await page.screenshot({ path: info.outputPath("overzicht.png") });
      await page.getByRole("button", { name: "Navigatie inklappen" }).click();
      await expect(page.getByRole("button", { name: "Navigatie uitklappen" })).toBeVisible();
      await page.getByRole("button", { name: "Hoog contrast" }).click();
      await page.getByRole("button", { name: "Motion", exact: true }).click();
      await page.reload();
      await expect(page.locator("html")).toHaveAttribute("data-motion", "off");
      await expect(page.locator("html")).toHaveAttribute("data-contrast", "high");
      await expect(page.getByRole("heading", { name: "Command Center", exact: true })).toBeVisible();
      expect(await page.evaluate(() => document.getAnimations().filter(a => a.playState === "running").length)).toBe(0);
      await checkGeometry(page);
    });

    test("eerste inventaris toont een status zonder fictief percentage", async ({ page }, info) => {
      await page.route("**/api/v1/setup/status", async route => {
        const response = await route.fetch();
        await route.fulfill({ response, json: {
          ...await response.json(), state: "inventoryRunning", initialSyncRunId: null,
          completedSteps: ["administrator", "tenant", "providers"], warnings: [],
        } });
      });
      await page.goto("/setup");
      await expect(page.getByText("De server maakt de inventarisatie aan.")).toBeVisible();
      await expect(page.getByRole("progressbar")).toHaveCount(0);
      await expect(page.locator("main .animate-pulse")).toHaveCount(0);
      await checkGeometry(page);
      await page.screenshot({ path: info.outputPath("installatie.png") });
    });

    test("filtervelden, knop en resultaat hebben eigen ruimte", async ({ page }) => {
      for (const route of ["/azure", "/people/users", "/mailboxes"]) {
        await page.goto(route);
        const filters = page.getByRole("region", { name: "Filters" });
        await expect(filters).toBeVisible();
        const overlap = await filters.evaluate(el => {
          const boxes = [...el.querySelectorAll("input, select, button, form + div, div:has(> form) + div")].map(node => node.getBoundingClientRect());
          return boxes.some((a, i) => boxes.slice(i + 1).some(b =>
            a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom));
        });
        expect(overlap).toBe(false);
        if (route === "/azure") {
          const open = page.getByRole("table").first().getByRole("link", { name: /^Open / }).first();
          await expect(open).toBeVisible();
          expect(await open.evaluate(el => {
            const range = document.createRange();
            range.selectNodeContents(el.firstChild!);
            return range.getClientRects().length;
          })).toBe(1);
        }
        await checkGeometry(page);
      }
    });

    test("één actieve uitvoering en beweging uit", async ({ page }, info) => {
      await page.route("**/api/v1/operations/overview", async route => {
        const response = await route.fetch();
        const snapshot = await response.json();
        await route.fulfill({ response, json: {
          ...snapshot, jobCounts: { ...snapshot.jobCounts, running: 1 },
        } });
      });
      await page.goto("/");
      const running = page.getByRole("link", { name: /^Bezig/ });
      await expect(running).toContainText("1");
      await expect(running).toHaveAttribute("href", "/operations/jobs?status=running");
      await expect.poll(() => page.evaluate(() => document.getAnimations().some(animation =>
        animation instanceof CSSAnimation && animation.animationName === "ambient"))).toBe(true);
      await checkGeometry(page);
      await page.screenshot({ path: info.outputPath("actief.png") });
      await page.getByRole("button", { name: "Motion", exact: true }).click();
      await expect.poll(() => page.evaluate(() => document.getAnimations().length)).toBe(0);
      await expect(running).toContainText("1");
    });

    test("filterresultaten en lege selectie", async ({ page }, info) => {
      await page.goto("/security/findings");
      const search = page.getByRole("searchbox", { name: /Doorzoek geladen/ });
      await expect(page.getByRole("table").first()).toBeVisible();
      await page.getByRole("group", { name: "Ernst" }).getByRole("button", { name: /^Hoog/ }).click();
      await expect(page.getByRole("group", { name: "Ernst" }).getByRole("button", { name: /^Hoog/ })).toHaveAttribute("aria-pressed", "true");
      const first = page.getByRole("table").first().getByRole("button").first();
      await first.click();
      await expect(first).toHaveAttribute("aria-expanded", "true");
      await checkGeometry(page);
      await page.screenshot({ path: info.outputPath("selectie.png") });
      await page.keyboard.press("Escape");
      await expect(first).toHaveAttribute("aria-expanded", "false");
      await expect(first).toBeFocused();
      await search.fill("geen-match-observatory");
      await expect(page.getByText("Geen bevindingen voor deze selectie")).toBeVisible();
      await expect(page.getByRole("table")).toHaveCount(0);
      await checkGeometry(page);
      await page.screenshot({ path: info.outputPath("leeg.png") });
      await page.getByRole("button", { name: "Wis filters" }).click();
      await expect(page.getByRole("table").first()).toBeVisible();
    });

    test("bij een providerfout blijft de onafhankelijke werkvoorraad bereikbaar", async ({ page }, info) => {
      await page.route("**/api/v1/providers", route => route.fulfill({
        status: 403, contentType: "application/problem+json",
        json: { title: "Geen toegang tot providers", detail: "Controleer je rol.", status: 403, code: "provider.accessDenied" },
      }));
      await page.goto("/");
      await expect(page.getByText("Providerstatus onbekend", { exact: false }).first()).toBeVisible();
      await expect(page.getByRole("link", { name: /Alle bevindingen/ })).toBeVisible();
      await expect(page.getByRole("button", { name: "Providertoestand onbekend" })).toBeVisible();
      await checkGeometry(page);
      const message = await page.getByText("Providerstatus onbekend", { exact: true }).boundingBox();
      const details = await page.getByRole("link", { name: "Verbindingsdetails" }).boundingBox();
      expect(details!.y).toBeGreaterThan(message!.y + message!.height);
      await page.screenshot({ path: info.outputPath("fout.png") });
    });
  });
}
