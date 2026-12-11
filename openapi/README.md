# OpenAPI contracts

- `mcop-mvp.openapi.yaml` is het enige canonieke publieke MVP-contract.
- `internal-worker-api-v1.yaml` is het interne control-planecontract en wordt nooit via de publieke reverse proxy gepubliceerd.

ASP.NET-generated OpenAPI must be checked for compatibility with these contracts in CI. Een tweede concurrerend public API-bestand is niet toegestaan.
