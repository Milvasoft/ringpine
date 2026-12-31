# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM node:22-alpine AS ui
WORKDIR /src
COPY brand.json ./
COPY ui/package.json ui/package-lock.json ./ui/
RUN cd ui && npm ci --no-audit --no-fund
COPY ui ./ui
RUN mkdir -p src/Server && cd ui && npx vite build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS server
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Server/Server.csproj ./src/Server/
RUN dotnet restore src/Server
COPY src/Server ./src/Server
COPY --from=ui /src/src/Server/wwwroot ./src/Server/wwwroot
RUN dotnet publish src/Server -c Release -o /app --no-restore -p:UseAppHost=false && basename "$(ls /app/*.Server.dll)" > /app/server.name

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=server /app ./
COPY deploy/entrypoint.sh /entrypoint.sh
RUN sed -i 's/\r$//' /entrypoint.sh && chmod +x /entrypoint.sh && mkdir /data && chown app /data
USER app
VOLUME /data
EXPOSE 8080 4317
ENV ASPNETCORE_HTTP_PORTS= RINGPINE_DATA_DIR=/data DOTNET_gcServer=1 DOTNET_TieredPGO=1
# The MCP Registry checks this name before it lists the image
LABEL io.modelcontextprotocol.server.name="io.github.Milvasoft/ringpine"
HEALTHCHECK --interval=10s --timeout=4s --start-period=20s CMD ["/entrypoint.sh", "--health"]
ENTRYPOINT ["/entrypoint.sh"]
