import { cn } from "@/lib/ui/cn";

export function McopMark({ className, title = "MCOP" }: { className?: string; title?: string }) {
  return (
    <svg
      aria-label={title}
      className={cn("size-9 shrink-0", className)}
      role="img"
      viewBox="0 0 64 64"
      xmlns="http://www.w3.org/2000/svg"
    >
      <path d="M17 48.5h-1.5A11.5 11.5 0 0 1 14 25.6 18.5 18.5 0 0 1 49.7 27 11 11 0 0 1 48.5 48.8H46" fill="none" stroke="currentColor" strokeLinecap="round" strokeWidth="5.5" />
      <path d="M17 45h7.5c3.6 0 4.3-13 9.5-13h13" fill="none" stroke="var(--brand)" strokeLinecap="round" strokeLinejoin="round" strokeWidth="5.5" />
      <circle cx="18" cy="45" fill="var(--brand)" r="5" />
      <circle cx="47" cy="32" fill="var(--surface)" r="7" stroke="currentColor" strokeWidth="4.5" />
      <circle cx="47" cy="32" fill="var(--success)" r="3.25" />
    </svg>
  );
}
