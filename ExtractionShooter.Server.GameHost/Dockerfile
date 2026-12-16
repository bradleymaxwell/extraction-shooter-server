FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["ExtractionShooter.Server.GameHost/ExtractionShooter.Server.GameHost.csproj", "ExtractionShooter.Server.GameHost/"]
COPY ["ExtractionShooter.Server/ExtractionShooter.Server.csproj", "ExtractionShooter.Server/"]
RUN dotnet restore "ExtractionShooter.Server.GameHost/ExtractionShooter.Server.GameHost.csproj"
COPY . .
WORKDIR "/src/ExtractionShooter.Server.GameHost"
RUN dotnet build "./ExtractionShooter.Server.GameHost.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./ExtractionShooter.Server.GameHost.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "ExtractionShooter.Server.GameHost.dll"]
