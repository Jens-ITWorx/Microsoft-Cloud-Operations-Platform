"use client";

import { useId, useState } from "react";

import { cn } from "@/lib/ui/cn";

interface CloudOperationsMapProps {
  className?: string;
  compact?: boolean;
  inverse?: boolean;
}

const stages = [
  {
    label: "Identity",
    title: "Context vastleggen",
    description: "Tenant, actor en doelobject worden gecontroleerd vóór er iets verandert.",
    x: 44,
    y: 56,
  },
  {
    label: "Policy",
    title: "Veiligheid toetsen",
    description: "Capabilities, beschermde objecten en dataversheid bepalen wat veilig beschikbaar is.",
    x: 142,
    y: 30,
  },
  {
    label: "Actie",
    title: "Impact vooraf tonen",
    description: "Preview, guardrails en bevestiging gaan vóór elke gecontroleerde uitvoering.",
    x: 240,
    y: 56,
  },
  {
    label: "Audit",
    title: "Resultaat bewijzen",
    description: "Validatie, uitkomst en correlation-ID sluiten de beheeractie auditwaardig af.",
    x: 338,
    y: 30,
  },
] as const;

export function CloudOperationsMap({ className, compact = false, inverse = false }: CloudOperationsMapProps) {
  const [activeStageIndex, setActiveStageIndex] = useState(0);
  const gradientId = useId();
  const detailId = useId();
  const activeStage = stages[activeStageIndex];

  return (
    <figure
      className={cn("operations-map group", compact && "operations-map--compact", inverse && "operations-map--inverse", className)}
    >
      <svg aria-hidden="true" className="w-full" viewBox="0 0 382 104">
        <defs>
          <linearGradient id={gradientId} x1="0" x2="1">
            <stop offset="0" stopColor="var(--brand)" />
            <stop offset="0.58" stopColor="var(--governance)" />
            <stop offset="1" stopColor="var(--success)" />
          </linearGradient>
        </defs>
        <path className="operations-map__rail" d="M44 56 C84 56 102 30 142 30 S200 56 240 56 S298 30 338 30" />
        <path
          className="operations-map__flow"
          d="M44 56 C84 56 102 30 142 30 S200 56 240 56 S298 30 338 30"
          stroke={`url(#${gradientId})`}
        />
        {stages.map((stage, index) => (
          <g
            className="operations-map__node"
            data-active={!compact && activeStageIndex === index ? "true" : undefined}
            key={stage.label}
          >
            <circle className="operations-map__halo" cx={stage.x} cy={stage.y} r="16" />
            <circle className="operations-map__dot" cx={stage.x} cy={stage.y} r="5" />
            <text className="operations-map__label" textAnchor="middle" x={stage.x} y={stage.y + 30}>
              {stage.label}
            </text>
          </g>
        ))}
      </svg>

      {compact ? (
        <figcaption className="sr-only">
          MCOP controleert iedere beheeractie van identity en policy tot uitvoering, validatie en auditbewijs.
        </figcaption>
      ) : (
        <>
          <div aria-label="Stappen in de veilige beheercyclus" className="operations-map__stages" role="group">
            {stages.map((stage, index) => {
              const isActive = activeStageIndex === index;

              return (
                <button
                  aria-controls={detailId}
                  aria-label={`${stage.label}: ${stage.title}. ${stage.description}`}
                  aria-pressed={isActive}
                  className="operations-map__stage"
                  data-active={isActive ? "true" : undefined}
                  key={stage.label}
                  onClick={() => setActiveStageIndex(index)}
                  onFocus={() => setActiveStageIndex(index)}
                  onPointerEnter={() => setActiveStageIndex(index)}
                  type="button"
                >
                  <span className="operations-map__stage-index" aria-hidden="true">
                    {String(index + 1).padStart(2, "0")}
                  </span>
                  <span className="operations-map__stage-label">{stage.label}</span>
                </button>
              );
            })}
          </div>

          <figcaption className="operations-map__caption" id={detailId}>
            <span className="operations-map__signal" aria-hidden="true" />
            <span className="operations-map__caption-copy">
              <strong>{activeStage.title}</strong>
              <span>{activeStage.description}</span>
            </span>
          </figcaption>
        </>
      )}
    </figure>
  );
}
