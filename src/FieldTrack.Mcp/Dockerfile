# Build context: the repository root (see docker-compose.yml). Same base images as src/FieldTrack.Api/Dockerfile.
# Base images are pinned by digest (tags are mutable); the tag is kept for readability and is ignored by Docker.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

# Restore first so the package layer is cached until the project or a package version changes.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/FieldTrack.Mcp/FieldTrack.Mcp.csproj src/FieldTrack.Mcp/
RUN dotnet restore src/FieldTrack.Mcp/FieldTrack.Mcp.csproj

COPY src/FieldTrack.Mcp/ src/FieldTrack.Mcp/
RUN dotnet publish src/FieldTrack.Mcp/FieldTrack.Mcp.csproj --configuration Release --no-restore --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "FieldTrack.Mcp.dll"]
