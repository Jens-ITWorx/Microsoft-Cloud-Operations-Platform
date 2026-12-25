import { cva, type VariantProps } from "class-variance-authority";
import { LoaderCircle } from "lucide-react";
import { ButtonHTMLAttributes } from "react";
import { cn } from "@/lib/ui/cn";

const buttonVariants = cva(
  "inline-flex items-center justify-center gap-2 rounded-control border border-transparent font-semibold transition-colors disabled:cursor-not-allowed disabled:opacity-55",
  {
    variants: {
      variant: {
        primary: "bg-brand text-on-brand hover:bg-brand-strong",
        secondary: "border-border bg-surface text-ink hover:border-brand/40 hover:bg-surface-raised",
        danger: "bg-danger text-on-brand hover:brightness-95",
        ghost: "text-muted hover:bg-surface-raised hover:text-ink",
      },
      size: { icon: "size-10 p-0", sm: "min-h-10 px-3 text-xs", md: "min-h-10 px-4 text-sm" },
    },
    defaultVariants: { variant: "primary", size: "md" },
  },
);

export interface ButtonProps extends ButtonHTMLAttributes<HTMLButtonElement>, VariantProps<typeof buttonVariants> {
  loading?: boolean;
}

export function Button({ className, variant, size, loading, children, disabled, ...props }: ButtonProps) {
  return (
    <button className={cn(buttonVariants({ variant, size }), className)} disabled={disabled || loading} {...props}>
      {loading ? <LoaderCircle className="animate-spin" size={16} aria-hidden="true" /> : null}
      {children}
    </button>
  );
}
