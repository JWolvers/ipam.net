# syntax=docker/dockerfile:1
ARG VERSION=dev

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080
# No extra packages or capabilities needed: discovery is ping + plain TCP + reading
# the ARP table of the container's own network namespace, all unprivileged.
# (For automatic MAC discovery on a LAN, run with `network_mode: host` — still no caps.)

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG VERSION
WORKDIR /src
COPY ["src/Ipam/Ipam.csproj", "src/Ipam/"]
RUN dotnet restore "src/Ipam/Ipam.csproj"
COPY . .
RUN dotnet publish "src/Ipam/Ipam.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
ARG VERSION
LABEL org.opencontainers.image.title="IPAM" \
      org.opencontainers.image.description="IP address & device tracker (C# / Blazor, .NET 10, SQLite)" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.licenses="AGPL-3.0-or-later"
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080 \
    DATA_PATH=/data/ipam.db \
    POLL_INTERVAL_SECONDS=30 \
    ONLINE_WINDOW_SECONDS=120
VOLUME ["/data"]
ENTRYPOINT ["dotnet", "Ipam.dll"]
