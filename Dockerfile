# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# csproj on its own first: the restore layer only gets rebuilt when dependencies change
COPY OrderService/OrderService.csproj OrderService/
RUN dotnet restore OrderService/OrderService.csproj

COPY OrderService/ OrderService/
# no -r / --self-contained, so this is framework-dependent and relies on the aspnet runtime image
RUN dotnet publish OrderService/OrderService.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

# ---- runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# aspnet:8.0 was last rebuilt on 2026-11-10 (.NET 8 EOL) and already has fixable HIGH CVEs
# in Debian packages, so the OS fixes have to be pulled in here. See WORKLOG.md.
# CI passes today's date as APT_REFRESH so this layer is not served from cache forever.
ARG APT_REFRESH=local
RUN echo "apt refresh: ${APT_REFRESH}" \
    && apt-get update \
    && apt-get upgrade -y \
    && rm -rf /var/lib/apt/lists/*

RUN adduser --disabled-password --gecos "" appuser
COPY --from=build /app/publish .

# files stay owned by root and read-only for appuser on purpose, the app never writes to /app
USER appuser

# .NET 8 images listen on 8080 by default (ASPNETCORE_HTTP_PORTS), no privileged port needed
EXPOSE 8080

# No HEALTHCHECK here: the aspnet image has no curl/wget and I didn't want to install one
# just for that. The deploy job checks /health from outside instead.
ENTRYPOINT ["dotnet", "OrderService.dll"]
