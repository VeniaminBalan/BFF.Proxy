# Commands

- Build: `dotnet build BFF.Proxy.slnx`
- Tests, no Docker: `dotnet test BFF.Proxy.slnx --filter "TestCategory!=Keycloak"`
- All tests (as CI; `Keycloak` category needs Docker): `dotnet test BFF.Proxy.slnx`
- One class / test: `dotnet test BFF.Proxy.slnx --filter "FullyQualifiedName~LogoutTests"`
- Run: `dotnet run --project BFF.Proxy` (profile `http` → http://localhost:5000, Development). Needs Keycloak + `ReverseProxy:BackendAddress` in gitignored `BFF.Proxy/appsettings.Development.json`; startup fails fast if `Keycloak:*` or backend address missing.
- Watch: `dotnet watch run --project BFF.Proxy --launch-profile http`
- Docker: `docker build -f BFF.Proxy/Dockerfile .` ; `docker compose up --build` (needs `.env`).

## Windows notes
- Shell is PowerShell (Git Bash also available). Quote `--filter` values.
- Repo stores LF (`git ls-files --eol` → `i/lf`), `core.autocrlf=true` so working copy is CRLF; Serena `line_ending: lf`. Don't mass-convert line endings.
- `.vscode/tasks.json` mirrors these: `build` (default, launch.json preLaunchTask), `test`, `test (skip Keycloak)`, `watch`, `docker: build image`, `docker: compose up`. There is no NuGet package in this repo.
