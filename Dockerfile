FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY BitSprint.csproj ./
RUN dotnet restore BitSprint.csproj

COPY Components/ Components/
COPY Data/ Data/
COPY Models/ Models/
COPY Services/ Services/
COPY wwwroot/ wwwroot/
COPY Program.cs appsettings.json ./
RUN dotnet publish BitSprint.csproj --configuration Release --no-restore \
    --self-contained false --output /app/publish -warnaserror
RUN test -n "$(find /app/publish/wwwroot/_framework -maxdepth 1 -type f \
    \( -name blazor.web.js -o -name 'blazor.web.*.js' \) -size +0c -print -quit)" \
    || { echo 'Missing published Blazor script.' >&2; exit 1; }

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://0.0.0.0:10000
EXPOSE 10000
USER $APP_UID
ENTRYPOINT ["dotnet", "BitSprint.dll"]
