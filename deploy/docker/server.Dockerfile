# syntax=docker/dockerfile:1.10
# One image for every BlueMail .NET process (docs/00 D1). The process is chosen by the first argument:
#   docker run bluemail/server identity|api|mx|outbound|submission|imap
# mx binds port 25 as a non-root user: run it with sysctl net.ipv4.ip_unprivileged_port_start=25 (compose does).
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props BlueMail.slnx .editorconfig nuget.config ./
COPY src/ src/
# BlueID.AspNetCore comes from GitHub Packages (BlueID docs/11 section 6): the token is the build secret github_packages_token,
# read into the environment of this step only, never into a layer. Without it restore fails with 401.
RUN --mount=type=secret,id=github_packages_token,env=GITHUB_PACKAGES_TOKEN \
    { test -n "${GITHUB_PACKAGES_TOKEN:-}" || { echo "build secret github_packages_token is missing (BlueID docs/11 section 6)" >&2; exit 1; }; } \
 && dotnet publish src/BlueMail.Identity -c Release -o /out/identity --nologo \
 && dotnet publish src/BlueMail.Api -c Release -o /out/api --nologo \
 && dotnet publish src/BlueMail.Mx -c Release -o /out/mx --nologo \
 && dotnet publish src/BlueMail.Outbound -c Release -o /out/outbound --nologo \
 && dotnet publish src/BlueMail.Submission -c Release -o /out/submission --nologo \
 && dotnet publish src/BlueMail.Imap -c Release -o /out/imap --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS runtime
# libgssapi-krb5-2: loaded by Npgsql at start (GSS/Kerberos probing); absent it logs an error.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
RUN groupadd -g 10001 bluemail && useradd -u 10001 -g bluemail -M -s /usr/sbin/nologin bluemail \
 && mkdir -p /var/log/bluemail && chown bluemail:bluemail /var/log/bluemail
COPY --from=build /out/ /app/
COPY deploy/docker/server-entrypoint.sh /usr/local/bin/bluemail
RUN chmod 0755 /usr/local/bin/bluemail
USER bluemail
ENV ASPNETCORE_HTTP_PORTS=8080 BM_LOG_DIR=/var/log/bluemail DOTNET_gcServer=1
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=3s --retries=5 CMD ["/usr/local/bin/bluemail", "healthcheck"]
ENTRYPOINT ["/usr/local/bin/bluemail"]
