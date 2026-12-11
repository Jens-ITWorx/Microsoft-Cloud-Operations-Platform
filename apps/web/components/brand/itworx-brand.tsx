import Image from "next/image";
import { cn } from "@/lib/ui/cn";

export function ItworxBrand({ className }: { className?: string }) {
  return (
    <Image
      alt="ITWorx.tech"
      className={cn("h-auto w-40 object-contain", className)}
      height={203}
      priority
      sizes="(min-width: 640px) 160px, 144px"
      src="/brand/itworx-wordmark.png"
      unoptimized
      width={905}
    />
  );
}
