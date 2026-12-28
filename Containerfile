FROM docker.io/library/node:24-alpine AS scripts
WORKDIR /src
COPY src/HomeBudget/package.json src/HomeBudget/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/HomeBudget/tsconfig.json ./
COPY src/HomeBudget/Scripts ./Scripts
RUN npx tsc

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/HomeBudget/HomeBudget.csproj ./
RUN dotnet restore
COPY src/HomeBudget ./
COPY --from=scripts /src/wwwroot/js ./wwwroot/js
RUN dotnet publish --no-restore -c Release -p:SkipTypeScript=true -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
# The volume mounted here takes this folder's owner the first time it is used.
RUN mkdir /data && chown $APP_UID /data
USER $APP_UID
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "HomeBudget.dll"]
