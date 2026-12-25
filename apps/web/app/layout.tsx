import type { Metadata } from "next";
import { GeistMono, GeistSans } from "geist/font";
import { cookies } from "next/headers";
import { AppShell } from "@/components/shell/app-shell";
import { Providers } from "@/components/shell/providers";
import "./globals.css";

export const metadata: Metadata = {
  title: "MCOP | Microsoft Cloud Operations Platform",
  description: "Veilige, gecontroleerde Microsoft-cloudoperaties, ontwikkeld door ITWorx.tech.",
};

export default async function RootLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  const preferences = await cookies();
  const storedTheme = preferences.get("mcop-theme")?.value;
  const motion = preferences.get("mcop-motion")?.value;
  const contrast = preferences.get("mcop-contrast")?.value === "high" ? "high" : "normal";
  const theme = storedTheme === "light" || storedTheme === "system" ? storedTheme : "dark";
  return (
    <html lang="nl" data-theme={theme} data-motion={motion === "on" || motion === "off" ? motion : "system"} data-contrast={contrast} className={`${GeistSans.variable} ${GeistMono.variable}`} suppressHydrationWarning>
      <body>
        <Providers>
          <AppShell initialTheme={theme}>{children}</AppShell>
        </Providers>
      </body>
    </html>
  );
}
