#!/bin/sh
set -eu

APP_UID=1654
APP_GID=1654

if [ "$#" -gt 0 ] && [ "${1#-}" != "$1" ]; then
    set -- dotnet TwitchDropsBot.Console.dll "$@"
fi

if [ "$(id -u)" = "0" ]; then
    for dir in /app/Configuration /app/logs; do
        mkdir -p "$dir"
        chown -R "$APP_UID:$APP_GID" "$dir" 2>/dev/null || true
    done
    exec setpriv --reuid="$APP_UID" --regid="$APP_GID" --clear-groups -- tini -- "$@"
fi

exec tini -- "$@"
