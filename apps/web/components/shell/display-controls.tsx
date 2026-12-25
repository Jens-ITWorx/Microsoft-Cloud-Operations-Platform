"use client";

import { Contrast, Waves } from "lucide-react";
import { useSyncExternalStore } from "react";
import { ThemeControl, type Theme } from "./theme-control";

const reducedMotion = "(prefers-reduced-motion: reduce)";
const changed = "mcop:display";

function subscribe(update: () => void) {
  const media = window.matchMedia(reducedMotion);
  media.addEventListener("change", update);
  window.addEventListener(changed, update);
  return () => {
    media.removeEventListener("change", update);
    window.removeEventListener(changed, update);
  };
}

function preference(name: "motion" | "contrast", value: string) {
  document.documentElement.dataset[name] = value;
  document.cookie = `mcop-${name}=${value}; Path=/; Max-Age=31536000; SameSite=Lax`;
  window.dispatchEvent(new Event(changed));
}

function motionEnabled() {
  const { motion } = document.documentElement.dataset;
  return motion === "on" || (motion !== "off" && !window.matchMedia(reducedMotion).matches);
}

export function DisplayControls({ initialTheme }: { initialTheme: Theme }) {
  const motion = useSyncExternalStore(subscribe, motionEnabled, () => false);
  const contrast = useSyncExternalStore(subscribe, () => document.documentElement.dataset.contrast === "high", () => false);
  return (
    <div role="group" aria-label="Weergave" className="flex items-center text-xs text-muted">
      <button type="button" className="display-setting" aria-label="Motion" title={motion ? "Motion uitschakelen" : "Motion inschakelen"} aria-pressed={motion}
        onClick={() => preference("motion", motion ? "off" : "on")}>
        <Waves size={16} aria-hidden="true" /><span className="hidden xl:inline">Motion {motion ? "aan" : "uit"}</span>
      </button>
      <button type="button" className="display-setting" aria-label="Hoog contrast" title="Hoog contrast" aria-pressed={contrast}
        onClick={() => preference("contrast", contrast ? "normal" : "high")}>
        <Contrast size={16} aria-hidden="true" />
      </button>
      <ThemeControl initialTheme={initialTheme} />
    </div>
  );
}
