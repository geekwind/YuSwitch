# --- Build stage ---
# The project multi-targets net10.0 and net10.0-windows; the -f net10.0 flag
# forces the cross-platform TFM so Docker (Linux) can build it.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore with just the csproj first to leverage the layer cache.
COPY YuSwitch.csproj .
RUN dotnet restore YuSwitch.csproj

# Copy the rest of the source and publish.
COPY . .
RUN dotnet publish YuSwitch.csproj -c Release -f net10.0 -o /app/publish

# --- Runtime stage ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

EXPOSE 5078
ENTRYPOINT ["dotnet", "YuSwitch.dll"]
