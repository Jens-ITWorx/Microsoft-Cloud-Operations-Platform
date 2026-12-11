import { expect, test } from "@playwright/test";

test("alias GET and HEAD page routes canonicalize to the configured primary origin", async ({ request }) => {
  const webOrigin = new URL(process.env.MCOP_WEB_URL ?? "http://localhost:3000");
  const configuredOrigin = new URL(process.env.MCOP_PUBLIC_ORIGIN ?? webOrigin.origin);
  test.skip(
    configuredOrigin.origin === webOrigin.origin,
    "Draait in de geïsoleerde canonical-originbrowsergate met een afzonderlijke lokale primaire host.",
  );

  const requestPath = "/login?returnUrl=%2Fsettings%2Fproviders";
  const headers = {
    Host: "alias.mcop.example.test",
    "X-Forwarded-Proto": configuredOrigin.protocol.slice(0, -1),
  };

  for (const method of ["GET", "HEAD"] as const) {
    const response = method === "GET"
      ? await request.get(requestPath, { headers, maxRedirects: 0 })
      : await request.head(requestPath, { headers, maxRedirects: 0 });

    expect(response.status()).toBe(308);
    const locationHeader = response.headers().location;
    expect(locationHeader).toBeTruthy();
    const location = new URL(locationHeader);
    expect(location.origin).toBe(configuredOrigin.origin);
    expect(location.pathname).toBe("/login");
    expect(location.searchParams.get("returnUrl")).toBe("/settings/providers");
    expect(response.headers()["set-cookie"]).toBeUndefined();
  }

});
