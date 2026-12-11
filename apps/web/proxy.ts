import { NextResponse } from "next/server";
import type { NextRequest } from "next/server";

function buildContentSecurityPolicy(nonce: string) {
  const development = process.env.NODE_ENV === "development";
  return [
    "default-src 'self'",
    "base-uri 'none'",
    "frame-ancestors 'none'",
    "object-src 'none'",
    "form-action 'self'",
    "img-src 'self' data:",
    "font-src 'self'",
    `script-src 'self' 'nonce-${nonce}' 'strict-dynamic'${development ? " 'unsafe-eval'" : ""}`,
    "style-src 'self' 'unsafe-inline'",
    "connect-src 'self'",
    "worker-src 'self'",
    "manifest-src 'self'",
  ].join("; ");
}

function configuredPublicOrigin() {
  const configured = process.env.MCOP_PUBLIC_ORIGIN?.trim();
  if (!configured) {
    return null;
  }

  try {
    const origin = new URL(configured);
    if (
      !["http:", "https:"].includes(origin.protocol)
      || origin.username
      || origin.password
      || origin.pathname !== "/"
      || origin.search
      || origin.hash
    ) {
      return null;
    }
    return origin;
  } catch {
    return null;
  }
}

function requestOrigin(request: NextRequest) {
  const host = request.headers.get("host");
  const forwardedProtocol = request.headers
    .get("x-forwarded-proto")
    ?.split(",", 1)[0]
    ?.trim();
  const protocol = forwardedProtocol || request.nextUrl.protocol.slice(0, -1);
  if (!host || !["http", "https"].includes(protocol)) {
    return null;
  }

  try {
    return new URL(`${protocol}://${host}`).origin;
  } catch {
    return null;
  }
}

export function proxy(request: NextRequest) {
  if (request.method !== "GET" && request.method !== "HEAD") {
    return new NextResponse(null, {
      status: 405,
      headers: { Allow: "GET, HEAD" },
    });
  }

  const publicOrigin = configuredPublicOrigin();
  const incomingOrigin = requestOrigin(request);
  if (publicOrigin && incomingOrigin !== publicOrigin.origin) {
    const canonical = new URL(publicOrigin.origin);
    canonical.pathname = request.nextUrl.pathname;
    canonical.search = request.nextUrl.search;
    return new NextResponse(null, {
      status: 308,
      headers: { Location: canonical.toString() },
    });
  }

  const nonce = Buffer.from(crypto.randomUUID()).toString("base64");
  const contentSecurityPolicy = buildContentSecurityPolicy(nonce);
  const requestHeaders = new Headers(request.headers);
  requestHeaders.set("x-nonce", nonce);
  requestHeaders.set("Content-Security-Policy", contentSecurityPolicy);

  const response = NextResponse.next({
    request: { headers: requestHeaders },
  });
  response.headers.set("Content-Security-Policy", contentSecurityPolicy);
  return response;
}

export const config = {
  matcher: [
    {
      source: "/((?!api|signin-oidc|signout-callback-oidc|_next/static|_next/image|favicon.ico|icon.svg|icon.png).*)",
    },
  ],
};
