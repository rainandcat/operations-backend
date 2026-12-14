FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG SERVICE=Operations.Api
WORKDIR /repo
COPY src/ src/
RUN dotnet publish src/$SERVICE/$SERVICE.csproj -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build /publish .
USER $APP_UID
ENTRYPOINT ["dotnet"]
CMD ["Operations.Api.dll"]
