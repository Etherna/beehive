FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 1633

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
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
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Beehive.dll"]