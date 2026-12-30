# The simulator the Azure demo runs as a Container App (#156, #157). Build context: the repository root.
# Base images are pinned by digest (tags are mutable); the tag is kept for readability and is ignored by Docker.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

# Restore first so the package layer is cached until a project or package version changes.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/FieldTrack.Domain/FieldTrack.Domain.csproj src/FieldTrack.Domain/
COPY src/FieldTrack.Simulator/FieldTrack.Simulator.csproj src/FieldTrack.Simulator/
RUN dotnet restore src/FieldTrack.Simulator/FieldTrack.Simulator.csproj

COPY src/ src/
RUN dotnet publish src/FieldTrack.Simulator/FieldTrack.Simulator.csproj --configuration Release --no-restore --output /app

# ASP.NET Core runtime, as the API's image: bench ask's recorded runs host a stand-in model with Kestrel (#188).
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
COPY --from=build /app .
# Fleet and Scenario files, so arguments such as `demo --fleet fleets/demo.json` resolve against the working directory.
COPY src/FieldTrack.Simulator/fleets fleets/
# Read-only for the app user: the simulator writes its state and manifest wherever --state and --manifest point (/tmp).
USER $APP_UID
ENTRYPOINT ["dotnet", "FieldTrack.Simulator.dll"]
