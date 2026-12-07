FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY BitSprint.csproj ./
RUN dotnet restore BitSprint.csproj
COPY Components/ Components/
COPY Data/ Data/
COPY Deployment/ Deployment/
COPY Models/ Models/
COPY Services/ Services/
COPY wwwroot/ wwwroot/
COPY Program.cs appsettings.json ./
RUN dotnet publish BitSprint.csproj --configuration Release --no-restore --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_ENVIRONMENT=Production \
    RenderHosting__Enabled=true
EXPOSE 10000
USER $APP_UID
ENTRYPOINT ["dotnet", "BitSprint.dll"]
