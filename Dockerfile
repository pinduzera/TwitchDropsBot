# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY Directory.Build.props ./
COPY TwitchDropsBot.Core/TwitchDropsBot.Core.csproj TwitchDropsBot.Core/
COPY TwitchDropsBot.Console/TwitchDropsBot.Console.csproj TwitchDropsBot.Console/
RUN dotnet restore TwitchDropsBot.Console/TwitchDropsBot.Console.csproj

COPY TwitchDropsBot.Core/ TwitchDropsBot.Core/
COPY TwitchDropsBot.Console/ TwitchDropsBot.Console/

WORKDIR /src/TwitchDropsBot.Console
RUN dotnet publish TwitchDropsBot.Console.csproj \
    -c "$BUILD_CONFIGURATION" \
    -o /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:8.0 AS final

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl ca-certificates gnupg \
    && curl -fsSL https://packages.microsoft.com/config/debian/12/packages-microsoft-prod.deb -o /tmp/microsoft-prod.deb \
    && dpkg -i /tmp/microsoft-prod.deb \
    && rm /tmp/microsoft-prod.deb \
    && apt-get update \
    && apt-get install -y --no-install-recommends libmsquic chromium fonts-liberation tini \
    && apt-get purge -y --auto-remove gnupg \
    && rm -rf /var/lib/apt/lists/*

ENV INSIDE_DOCKER=true \
    PUPPETEER_EXECUTABLE_PATH=/usr/bin/chromium \
    HOME=/app \
    DOTNET_NOLOGO=1 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

WORKDIR /app
COPY --from=build /app/publish ./
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh

RUN chmod +x /usr/local/bin/docker-entrypoint.sh \
    && mkdir -p /app/Configuration /app/logs \
    && chown -R "$APP_UID:$APP_UID" /app

VOLUME ["/app/Configuration", "/app/logs"]

ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
CMD ["dotnet", "TwitchDropsBot.Console.dll"]
