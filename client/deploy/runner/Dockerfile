# 服务端执行池的镜像（docs/server-runner-design.md）：同一个镜像两种用法
#   1. 执行节点：flyknit runner（领任务、每个任务起一个容器；需要挂宿主的 /var/run/docker.sock）
#   2. 任务容器：flyknit runner-exec（执行节点用 docker run 起，只读根目录、nobody 用户、去掉所有特权）
# 在 client/ 目录下构建：docker build -f deploy/runner/Dockerfile -t flyknit-runner:latest .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY src/Flyknit.Core/ src/Flyknit.Core/
COPY src/Flyknit.Cli/ src/Flyknit.Cli/
RUN dotnet publish src/Flyknit.Cli/Flyknit.Cli.csproj -c Release -o /out -p:UseAppHost=true

FROM mcr.microsoft.com/dotnet/runtime:8.0-bookworm-slim
# 执行节点要用 docker 命令起任务容器（只要客户端，不要守护进程）
COPY --from=docker:27-cli /usr/local/bin/docker /usr/local/bin/docker
COPY --from=build /out /opt/flyknit
RUN ln -s /opt/flyknit/flyknit /usr/local/bin/flyknit
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 FLYKNIT_RUNNER_HOME=/var/lib/flyknit-runner
USER 65534:65534
ENTRYPOINT []
CMD ["flyknit", "runner"]
