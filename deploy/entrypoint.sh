#!/bin/sh
# The program's file name carries the product name; server.name is written by the build.
exec dotnet "/app/$(cat /app/server.name)" "$@"
