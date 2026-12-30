FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Server/VRCX.Server.csproj Server/
RUN dotnet restore Server/VRCX.Server.csproj
COPY Sync/ Sync/
COPY Dotnet/MobileSync/ Dotnet/MobileSync/
COPY src/services/database/index.js src/services/database/
COPY Server/ Server/
RUN dotnet publish Server/VRCX.Server.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
COPY LICENSE .
RUN mkdir /data && chown app:app /data && chmod 700 /data
USER app
ENV VRCX_DATA=/data
EXPOSE 47853/tcp 8080/tcp
HEALTHCHECK --interval=30s --timeout=6s --start-period=10s --retries=3 CMD ["dotnet","VRCX.Server.dll","health"]
ENTRYPOINT ["dotnet","VRCX.Server.dll"]
