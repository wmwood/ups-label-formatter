FROM node:26.7.0-bookworm-slim AS web
WORKDIR /src/Web
COPY src/Web/ ./
RUN test "$(node --version)" = v26.7.0 \
    && npm install --global --no-audit --no-fund npm@12.0.2 \
    && test "$(npm --version)" = 12.0.2 \
    && npm ci \
    && npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS server
WORKDIR /src
COPY . .
RUN test ! -e sample-files \
    && dotnet restore src/Server/Server.csproj --locked-mode \
    && dotnet publish src/Server/Server.csproj --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS runtime
WORKDIR /app
COPY --from=server /out/ ./
COPY --from=web /src/Web/dist/web/browser/ ./wwwroot/
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Server.dll"]
