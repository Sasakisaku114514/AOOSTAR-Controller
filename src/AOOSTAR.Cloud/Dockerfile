FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props .
COPY src/AOOSTAR.Cloud/*.csproj src/AOOSTAR.Cloud/
COPY src/AOOSTAR.Cloud/*.cs src/AOOSTAR.Cloud/
COPY src/AOOSTAR.Cloud/appsettings.json src/AOOSTAR.Cloud/
RUN dotnet publish src/AOOSTAR.Cloud -c Release -o /out
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /data && chown app:app /data
USER app
ENV DataDirectory=/data ASPNETCORE_URLS=http://127.0.0.1:5086
ENTRYPOINT ["dotnet","AOOSTARController.Cloud.dll"]
