ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0.403-noble@sha256:212fe4cb74627d5adf9817a4088906ae3edff1bd853bb27565d4b46731efe61e
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0.15-noble@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e
FROM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY examples/demo-module/ examples/demo-module/
RUN dotnet restore examples/demo-module/DemoModule.csproj --locked-mode
RUN dotnet publish examples/demo-module/DemoModule.csproj -c Release --no-restore -o /publish/module
FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app
COPY --from=build /publish/module/ ./
ENV DOTNET_EnableDiagnostics=0 ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS=https://+:8443
USER 10001:10001
EXPOSE 8443
ENTRYPOINT ["dotnet", "DemoModule.dll"]
