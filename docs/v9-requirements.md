# EasyNetQ v9 — requirements and guidelines

Working document for the v9 rewrite. Edit as decisions change; the phase plan derives from this.

## Original requirements

1. Config syntax somewhat backwards compatible; compat may live in a separate project.
2. Everything runs on a generic pipeline with a dictionary-like context base.
3. Middleware layers: connection -> channel/queue -> consumer -> handler. Lower layers cannot modify higher ones.
4. High-level methods stay compatible; every feature is a fine-grained pipeline step.
5. RabbitMQ isolated into a transport library.
6. No reflection in core.
7. Roslyn source generators for discovery/wiring. Minimum Roslyn 5.0 (.NET SDK 10.0.100, the LTS); pinned via
   `EasyNetQGeneratorRoslynVersion`, independent of the Roslyn the tests use.
8. Minimal allocations.
9. AOT as the last phase.
10. Benchmark every phase.

## Confirmed decisions

- TFMs: netstandard2.0;net10.0;net11.0. netstandard2.0 restored 2026-08-31 (maintainer: key selling
  point). Mechanism: multi-target the existing csprojs with per-TFM package refs, PolySharp and `#if` — never a
  separate compat or "latest" assembly (NuGet TFM asset selection is the isolation mechanism; assembly splits
  break type identity and polyfills cannot cross assemblies). Known limits: .NET Framework consumers need
  SDK-style projects (the required generator runs in the compiler); pooled async builders are net-only, so the
  ns2.0 binaries allocate slightly more; net472 compile proof lives in EasyNetQ.Examples.NetFramework.
- Packages: EasyNetQ.Core + EasyNetQ.RabbitMQ; the EasyNetQ package id becomes the drop-in compat bundle.
- Compat: best effort. API shape kept, signatures may break; migration guide instead of an 8.x snapshot gate.
- Source generator: required for any assembly referencing Core.

## Guidelines added during the work

- Transport configurators own the lower layers: UseRabbitMq nests typed queue/channel/consumer/handler
  configurators. Top-level generic configurators remain only for portability and back-compat.
- Lifecycle pipelines are the surface for connection and consumer events (chosen over Mediator); `IEventBus` stays public.
- Types stay public where users can sensibly inherit from them and register their own version.
- Observability over logging: OpenTelemetry-conform tracing and metrics; the RabbitMQ client keeps the wire
  spans, EasyNetQ adds the semantic layer.
- Full RabbitMQ.Client 7.x alignment: do not build what the client already does (confirms tracking, recovery,
  callbacks, options).
- Every RabbitMQ.Client option is reachable through EasyNetQ; each has a sensible default, so the simple path
  needs no configuration. Settings apply at the scope the client applies them (e.g. prefetch per consumer,
  dispatch concurrency per channel), never widened to a shared max.

## Delivery

- One branch and one stacked PR per phase; every phase commits results/phase{N}.md with benchmark deltas.
- Allocation ceilings only ratchet down; reflection ban and no-client-reference-in-Core are test-enforced.
