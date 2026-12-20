FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app
EXPOSE 1633

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
RUN curl -SLO https://deb.nodesource.com/nsolid_setup_deb.sh
RUN chmod 500 nsolid_setup_deb.sh
RUN ./nsolid_setup_deb.sh 26
RUN apt-get install nodejs -y
WORKDIR /src
COPY . .
RUN dotnet restore "Beehive.sln"
RUN dotnet build "Beehive.sln" -c Release
RUN dotnet test --solution "Beehive.sln" -c Release

FROM build AS publish
RUN dotnet publish "src/Beehive/Beehive.csproj" -c Release -o /app/publish

FROM base AS final
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=publish /app/publish .
# The unprivileged user of the aspnet image: it reads the application folder, owned by root, and writes none of it.
USER $APP_UID
# Liveness of the process only: /livez depends on nothing else, and answers the localhost host only.
# A deployment moving beehive to another port overrides the test.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD curl -fsS http://localhost:1633/livez || exit 1
ENTRYPOINT ["dotnet", "Beehive.dll"]