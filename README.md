# OrderService

Small ASP.NET Core (.NET 8) API, containerized, scanned with Trivy and shipped through one GitHub
Actions workflow. Technical assessment.

- [WORKLOG.md](WORKLOG.md) - commands, decisions, what went wrong, written answers
- [docs/pipeline.md](docs/pipeline.md) - pipeline diagram
- [.github/workflows/ci.yml](.github/workflows/ci.yml) - the workflow
- [Dockerfile](Dockerfile)

## Run it

```
dotnet run --project OrderService
curl http://localhost:5084/health
curl http://localhost:5084/version
```

```
docker build -t orderservice:local .
docker run -d --name orderservice -p 8080:8080 -e APP_VERSION=local orderservice:local
curl http://localhost:8080/version
```

## Checks, same as CI

```
dotnet format --verify-no-changes
dotnet test
dotnet list package --vulnerable --include-transitive
trivy image --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 orderservice:local
```
