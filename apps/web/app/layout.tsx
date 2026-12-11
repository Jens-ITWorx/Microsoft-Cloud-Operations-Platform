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
  const storedTheme = (await cookies()).get("mcop-theme")?.value;
  const theme = storedTheme === "light" || storedTheme === "dark" ? storedTheme : "system";
  return (
    <html lang="nl" data-theme={theme} className={`${GeistSans.variable} ${GeistMono.variable}`} suppressHydrationWarning>
      <body>
        <Providers>
          <AppShell initialTheme={theme}>{children}</AppShell>
        </Providers>
      </body>
    </html>
  );
}
