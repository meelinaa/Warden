# Warden in a container, for the demo. It can control other containers, but no Windows services.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# Only a change of the packages makes a new restore necessary.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Warden/Warden.csproj src/Warden/
RUN dotnet restore src/Warden/Warden.csproj

COPY src/Warden/ src/Warden/
RUN dotnet publish src/Warden/Warden.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "Warden.dll"]
