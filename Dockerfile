# Stage 1: Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy all project files
COPY . .

# Build argument to select which project to build
ARG PROJECT_PATH
RUN dotnet publish "$PROJECT_PATH" -c Release -o /app/publish

# Stage 2: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .

# The CMD or ENTRYPOINT will be provided by docker-compose