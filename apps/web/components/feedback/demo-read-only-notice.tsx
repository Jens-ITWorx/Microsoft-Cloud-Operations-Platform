import { FlaskConical } from "lucide-react";

export function DemoReadOnlyNotice({
  title = "Alleen bekijken in de gastdemo",
  description = "Deze omgeving toont fictieve bedrijfsgegevens en de volledige werkwijze, maar maakt geen previews, jobs of wijzigingen aan.",
}: {
  title?: string;
  description?: string;
}) {
  return (
    <section className="rounded-card border border-brand/35 bg-brand/[0.07] p-4" role="status">
      <div className="flex items-start gap-3">
        <span className="grid size-9 shrink-0 place-items-center rounded-control bg-brand/10 text-brand"><FlaskConical size={17} aria-hidden="true" /></span>
        <div><h2 className="font-semibold">{title}</h2><p className="mt-1 text-sm leading-6 text-muted">{description}</p></div>
      </div>
    </section>
  );
}
