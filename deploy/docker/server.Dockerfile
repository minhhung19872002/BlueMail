# syntax=docker/dockerfile:1.10
# One image for every BlueMail .NET process (docs/00 D1). The process is chosen by the first argument:
#   docker run bluemail/server identity|api|mx|outbound|submission|imap
# mx binds port 25 as a non-root user: run it with sysctl net.ipv4.ip_unprivileged_port_start=25 (compose does).
# Overridden by the build context of the same name; empty by default.
FROM scratch AS blueid-feed

FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props BlueMail.slnx .editorconfig nuget.config ./
COPY src/ src/
# BlueID.AspNetCore (docs/13 5): from GitHub Packages with the build secret github_packages_token (never in a layer), or until
# it is published from a local feed given as the build context "blueid-feed" (compose: BM_BLUEID_FEED). Without a token the
# GitHub source is switched off, so restore uses only the local feed.
# (NuGet refuses an empty credential, so a missing token becomes a placeholder for the disabled source.)
RUN --mount=type=bind,from=blueid-feed,target=/feeds/blueid \
    --mount=type=secret,id=github_packages_token,env=GITHUB_PACKAGES_TOKEN \
    if [ -z "${GITHUB_PACKAGES_TOKEN:-}" ]; then export GITHUB_PACKAGES_TOKEN=none NO_TOKEN=1; fi \
 && dotnet nuget add source /feeds/blueid -n blueid-local --configfile nuget.config >/dev/null \
 && if [ -n "${NO_TOKEN:-}" ]; then dotnet nuget disable source blueid --configfile nuget.config >/dev/null; fi \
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
