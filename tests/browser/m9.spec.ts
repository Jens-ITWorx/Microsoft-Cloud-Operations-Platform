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

test("M9 operationele console combineert jobs, workers, syncs en workflows veilig", async ({ page }) => {
  await page.goto("/operations/jobs");

  await expect(page.getByRole("heading", { name: "Operationele console" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Auditintegriteit" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Workers" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Syncstatus" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Workflowhistory" })).toBeVisible();
  await expect(page.getByRole("region", { name: "Platformstatus" }).getByText("Gezond", { exact: true })).toBeVisible();

  await page.getByLabel("Bron").selectOption("workflow");
  await expect(page.getByRole("heading", { name: "Jobs en runs" }).locator("xpath=ancestor::section[1]")).toContainText("workflow");

  const exposure = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
    body: document.body.innerText.toLowerCase(),
  }));
  expect(exposure.local).toEqual([]);
  expect(exposure.session.filter((key) => !key.startsWith("__next_debug_channel:"))).toEqual([]);
  expect(exposure.body).not.toContain("access_token");
  expect(exposure.body).not.toContain("refresh_token");
  expect(exposure.body).not.toContain("client_secret");
});

test("M9 correlatiezoeking koppelt operations aan de append-only audittijdlijn", async ({ page }) => {
  await page.goto("/operations/jobs");
  const response = await page.request.get("/api/v1/operations/jobs?pageSize=100");
  expect(response.ok()).toBeTruthy();
  let operations = await response.json() as {
    items: Array<{ correlationId: string }>;
  };
  if (operations.items.length === 0) {
    await page.getByLabel("Doel of ticket").fill("M9 correlatie browserfixture");
    await page.getByRole("button", { name: "Supportbundel maken" }).click();
    const exportStatus = page.getByRole("heading", { name: "Exportstatus" }).locator("xpath=ancestor::section[1]");
    await expect(exportStatus.getByText("ready", { exact: true })).toBeVisible({ timeout: 20_000 });
    const refreshed = await page.request.get("/api/v1/operations/jobs?pageSize=100");
    expect(refreshed.ok()).toBeTruthy();
    operations = await refreshed.json() as {
      items: Array<{ correlationId: string }>;
    };
  }
  expect(operations.items.length).toBeGreaterThan(0);
  const auditResponse = await page.request.get("/api/v1/audit/events?pageSize=200");
  expect(auditResponse.ok()).toBeTruthy();
  const audit = await auditResponse.json() as {
    items: Array<{ correlationId: string }>;
  };
  const auditedCorrelations = new Set(audit.items.map((item) => item.correlationId));
  const correlationId = operations.items.find((item) => auditedCorrelations.has(item.correlationId))?.correlationId;
  expect(correlationId).toBeTruthy();

  await page.getByLabel("Correlatie-ID").fill(correlationId!);
  await page.getByRole("button", { name: "Zoeken", exact: true }).click();
  await expect(page.getByText(correlationId!, { exact: true }).first()).toBeVisible();
  await page.getByRole("link", { name: "Open volledige audittijdlijn" }).click();

  await expect(page).toHaveURL(/\/audit\?correlationId=/);
  await expect(page.getByRole("heading", { name: "Onveranderbare audit" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Integriteitscontrole" }).locator("xpath=ancestor::section[1]")).toContainText("Gezond");
  const events = page.getByRole("heading", { name: "Events" }).locator("xpath=ancestor::section[1]");
  await events.getByText("Technisch integriteitsbewijs").first().click();
  await expect(events.getByText(correlationId!, { exact: true }).first()).toBeVisible();
});

test("M9 audittijdlijn begrenst resultaten en houdt technisch bewijs beschikbaar op aanvraag", async ({ page }) => {
  const response = await page.request.get("/api/v1/audit/events?pageSize=200");
  expect(response.ok()).toBeTruthy();
  const audit = await response.json() as {
    items: Array<{
      eventType: string;
      classification: "internal" | "confidential" | "restricted";
      payloadHash: string;
    }>;
  };
  expect(audit.items.length).toBeGreaterThan(0);

  await page.goto("/audit");
  await expect(page.getByRole("heading", { name: "Onveranderbare audit" })).toBeVisible();
  const events = page.getByRole("heading", { name: "Events" }).locator("xpath=ancestor::section[1]");
  const timeline = events.getByRole("list", { name: "Audittijdlijn" });
  await expect(timeline.getByRole("listitem")).toHaveCount(Math.min(25, audit.items.length));

  const firstProof = events.getByText("Technisch integriteitsbewijs").first();
  const firstHash = events.getByText(audit.items[0].payloadHash, { exact: true }).first();
  await expect(firstProof).toBeVisible();
  await expect(firstHash).toBeHidden();
  await firstProof.click();
  await expect(firstHash).toBeVisible();

  if (audit.items.length > 25) {
    const pagination = events.getByRole("navigation", { name: "Paginering auditevents" });
    await expect(pagination).toContainText(`Pagina 1 van ${Math.ceil(audit.items.length / 25)}`);
    await pagination.getByRole("button", { name: "Paginering auditevents: volgende pagina" }).click();
    await expect(pagination).toContainText(`Pagina 2 van ${Math.ceil(audit.items.length / 25)}`);
    await expect(timeline.getByRole("listitem")).toHaveCount(Math.min(25, audit.items.length - 25));
  }

  const filterEvent = audit.items.find((event) => ["internal", "confidential", "restricted"].includes(event.classification))!;
  await page.getByLabel("Eventtype").fill(filterEvent.eventType);
  await page.getByLabel("Classificatie").selectOption(filterEvent.classification);
  const filteredResponse = page.waitForResponse((candidate) => {
    const url = new URL(candidate.url());
    return url.pathname.endsWith("/api/v1/audit/events")
      && url.searchParams.get("eventType") === filterEvent.eventType
      && url.searchParams.get("classification") === filterEvent.classification;
  });
  await page.getByRole("button", { name: "Filters toepassen" }).click();
  const filtered = await (await filteredResponse).json() as {
    items: Array<{ eventType: string; classification: string }>;
  };
  expect(filtered.items.every((event) => event.eventType === filterEvent.eventType)).toBeTruthy();
  expect(filtered.items.every((event) => event.classification === filterEvent.classification)).toBeTruthy();
  await expect(timeline.getByRole("listitem")).toHaveCount(Math.min(25, filtered.items.length));
});

test("M9 gecontroleerde supportbundel gebruikt redaction, expiry en eenmalige download", async ({ page }) => {
  const requestUrls: string[] = [];
  page.on("request", (request) => requestUrls.push(request.url()));
  await page.goto("/operations/jobs");

  await page.getByLabel("Doel of ticket").fill("M9 browser supportdiagnostiek");
  await page.getByRole("button", { name: "Supportbundel maken" }).click();
  const exportStatus = page.getByRole("heading", { name: "Exportstatus" }).locator("xpath=ancestor::section[1]");
  await expect(exportStatus.getByText("ready", { exact: true })).toBeVisible({ timeout: 20_000 });
  await expect(exportStatus).toContainText("support-safe-v1");
  await expect(exportStatus).toContainText("SHA-256");

  const downloadPromise = page.waitForEvent("download");
  await exportStatus.getByRole("button", { name: "Eenmalig downloaden" }).click();
  const download = await downloadPromise;
  expect(download.suggestedFilename()).toMatch(/^mcop-supportBundle-[0-9a-f]+\.zip$/);
  await expect(page.getByText(/is eenmalig gedownload/)).toBeVisible();
  expect(requestUrls.some((url) => url.includes("downloadGrant") || url.includes("token="))).toBeFalsy();

  const storage = await page.evaluate(() => ({
    local: Object.keys(localStorage),
    session: Object.keys(sessionStorage),
  }));
  expect(storage.local).toEqual([]);
  expect(storage.session.filter((key) => !key.startsWith("__next_debug_channel:"))).toEqual([]);
});
