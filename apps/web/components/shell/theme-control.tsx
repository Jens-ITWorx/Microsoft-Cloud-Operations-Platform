"use client";

import { Moon, Sun } from "lucide-react";
import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";

export type Theme = "system" | "light" | "dark";

export function ThemeControl({ initialTheme = "system" }: { initialTheme?: Theme }) {
  const [theme, setTheme] = useState<Theme>(initialTheme);
  const [resolvedTheme, setResolvedTheme] = useState<"light" | "dark">(initialTheme === "dark" ? "dark" : "light");

  useEffect(() => {
    if (theme !== "system") return;
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const sync = () => setResolvedTheme(media.matches ? "dark" : "light");
    const frame = requestAnimationFrame(sync);
    media.addEventListener("change", sync);
    return () => { cancelAnimationFrame(frame); media.removeEventListener("change", sync); };
  }, [theme]);

  function toggleTheme() {
    const next = resolvedTheme === "dark" ? "light" : "dark";
    document.documentElement.dataset.theme = next;
    document.cookie = `mcop-theme=${next}; Path=/; Max-Age=31536000; SameSite=Lax`;
    setResolvedTheme(next);
    setTheme(next);
  }

  const nextLabel = resolvedTheme === "dark" ? "licht" : "donker";
  const Icon = resolvedTheme === "dark" ? Sun : Moon;
  return (
    <Button aria-label={`Overschakelen naar ${nextLabel} thema`} onClick={toggleTheme} size="icon" title={`Overschakelen naar ${nextLabel} thema`} type="button" variant="ghost">
      <Icon size={17} aria-hidden="true" />
    </Button>
  );
}
