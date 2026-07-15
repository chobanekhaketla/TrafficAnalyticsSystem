# Stage 1: Build
FROM mcr.microsoft.com/dotnet/sdk:9.0@sha256:01d19ab413d40b00379bb3bc74f5c6df583baf25ca7d49b38f21e5f9cfcc79af AS build
WORKDIR /src

# Copy project files for restore layer caching
COPY Traffic.Core/Traffic.Core.csproj Traffic.Core/
COPY Traffic.Ingestion.Proxy/Traffic.Ingestion.Proxy.csproj Traffic.Ingestion.Proxy/
COPY Traffic.Analytics.Engine/Traffic.Analytics.Engine.csproj Traffic.Analytics.Engine/
COPY Traffic.Dashboard/Traffic.Dashboard.csproj Traffic.Dashboard/
COPY Traffic.Simulator/Traffic.Simulator.csproj Traffic.Simulator/
COPY Traffic.SchemaRegistry/Traffic.SchemaRegistry.csproj Traffic.SchemaRegistry/
COPY Traffic.Database.Migrations/Traffic.Database.Migrations.csproj Traffic.Database.Migrations/
# Restore dependencies (cached until any csproj changes)
ARG PROJECT_PATH
RUN dotnet restore "$PROJECT_PATH"

# Copy all remaining source files and publish
COPY . .
RUN dotnet publish "$PROJECT_PATH" -c Release -o /app/publish

# Stage 2: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:9.0@sha256:160a161219e2a28ab2a7ca573a08c9edbca13b715d29d02fff2df1ad2bc695c4
RUN apt-get update && apt-get install -y curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
USER app

# No blanket HEALTHCHECK here — not every service built from this image serves
# HTTP (simulator, migrate are background workers). Services that expose an
# HTTP health endpoint declare their own healthcheck in docker-compose.yml.

# The CMD or ENTRYPOINT will be provided by docker-compose