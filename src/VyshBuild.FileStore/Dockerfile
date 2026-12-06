FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY src/VyshBuild.FileStore/VyshBuild.FileStore.csproj src/VyshBuild.FileStore/
RUN dotnet restore src/VyshBuild.FileStore/VyshBuild.FileStore.csproj
COPY src/VyshBuild.FileStore/ src/VyshBuild.FileStore/
WORKDIR /src/src/VyshBuild.FileStore
RUN dotnet publish -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8081
EXPOSE 8081
ENTRYPOINT ["dotnet", "VyshBuild.FileStore.dll"]
