FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY DeadInaktiveTracker.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:9.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /data
ENV DATA_DIR=/data
ENTRYPOINT ["dotnet", "DeadInaktiveTracker.dll"]
