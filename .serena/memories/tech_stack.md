# Tech stack

- .NET 10 (`net10.0`), C# latest, nullable + implicit usings on. Solution file is `BFF.Proxy.slnx` (XML slnx format).
- Central Package Management: versions only in root `Directory.Packages.props`; `PackageReference` has no `Version`. The props file also isolates this repo from the parent repo's CPM.
- Key packages: `Microsoft.AspNetCore.Authentication.OpenIdConnect` (cookie + OIDC), `Yarp.ReverseProxy` (routes/clusters via `LoadFromMemory`), StackExchange.Redis cache + DataProtection, `AspNetCore.HealthChecks.Redis`, OpenTelemetry (OTLP exporter), Serilog (`writeToProviders: true` so the OTel log provider survives; console JSON outside Development), Aspire `ServiceDiscovery` + `Http.Resilience`.
- Tests: NUnit 4 + NUnit.Analyzers, `Microsoft.AspNetCore.Mvc.Testing`, WireMock.Net (fake Keycloak + backend), Testcontainers.Keycloak (Phase Two image), AngleSharp (parse Keycloak login HTML).
- Redis optional: unset `ConnectionStrings:Redis` → in-memory distributed cache (single instance only).
- Docker: `BFF.Proxy/Dockerfile`, build context = repo root (needs `Directory.Packages.props`); defaults `ASPNETCORE_ENVIRONMENT=Production`, port 8080. `docker-compose.yml` = BFF + Redis, reads `.env` (template `.env.example`).
- CI: `.github/workflows/build.yml` (restore/build Release/test all categories incl. Keycloak on ubuntu Docker); `docker-publish.yml` on `v*.*.*` tags reuses build.yml then pushes to GHCR. Actions pinned by SHA.
