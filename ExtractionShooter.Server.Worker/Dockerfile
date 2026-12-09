FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
USER $APP_UID
WORKDIR /app

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["ExtractionShooter.Server.Worker/ExtractionShooter.Server.Worker.csproj", "ExtractionShooter.Server.Worker/"]
COPY ["ExtractionShooter.Server/ExtractionShooter.Server.csproj", "ExtractionShooter.Server/"]
RUN dotnet restore "ExtractionShooter.Server.Worker/ExtractionShooter.Server.Worker.csproj"
COPY . .
WORKDIR "/src/ExtractionShooter.Server.Worker"
RUN dotnet build "ExtractionShooter.Server.Worker.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "ExtractionShooter.Server.Worker.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "ExtractionShooter.Server.Worker.dll"]
