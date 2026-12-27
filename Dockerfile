# --- Build stage ---
# The project multi-targets net10.0 and net10.0-windows; the -f net10.0 flag
# forces the cross-platform TFM so Docker (Linux) can build it.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Use the same SDK policy for restore and publish. Skip Windows desktop packs.
COPY global.json YuSwitch.csproj ./
RUN dotnet restore YuSwitch.csproj -p:TargetFramework=net10.0

# Copy the rest of the source and publish.
COPY . .
RUN dotnet publish YuSwitch.csproj -c Release -f net10.0 --no-restore -o /app/publish

# --- Runtime stage ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:5078
EXPOSE 5078
ENTRYPOINT ["dotnet", "YuSwitch.dll"]
