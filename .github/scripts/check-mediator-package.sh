#!/usr/bin/env bash
# Builds and runs small applications against packed Warp packages, as a user would. What only a real package shows:
# the source generator reaches an application exactly once whichever package it references (twice does not compile,
# never leaves the handler unregistered), and Moberg.Warp.Mediator alone brings neither Warp.Core nor EF Core.
#
# Usage: check-mediator-package.sh <folder with Moberg.Warp.*.nupkg>   (needs Mediator, Core and Worker)
set -euo pipefail

feed=$(cd "$1" && pwd)
# The version from the file name, which NuGet normalises (1.2.0.0 -> 1.2.0).
package=$(ls "$feed"/Moberg.Warp.Mediator.[0-9]*.nupkg)
version=$(basename "$package" .nupkg)
version=${version#Moberg.Warp.Mediator.}

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
# A packages folder of its own: one restored earlier under the same version would be used instead of the feed's.
export NUGET_PACKAGES="$work/packages"

cat > "$work/nuget.config" <<XML
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
    <add key="local" value="$feed" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
    <packageSource key="local"><package pattern="Moberg.Warp.*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML

check() {
  local name=$1 allow_core=$2
  shift 2
  local app="$work/$name" references=""
  for id in "$@"; do
    references+="<PackageReference Include=\"$id\" Version=\"$version\" />"
  done

  # With Warp.Core there are jobs too: the generator must register the application's own job handler, once, and emit the
  # dispatch the worker uses.
  local job_check="" job_types=""
  if [[ $allow_core == true ]]; then
    job_check=$(cat <<'CS'
var jobHandlers = new ServiceCollection().AddWarpMediator().Count(x => x.ImplementationType == typeof(WorkHandler));
if (jobHandlers != 1 || typeof(Work).Assembly.GetType("Warp.Core.Handlers.Generated.GeneratedJobDispatcher") is null)
{
    throw new InvalidOperationException($"The generator did not take care of the job handler (registered {jobHandlers} times)");
}
CS
)
    job_types=$(cat <<'CS'
public sealed class Work : IJob;

public sealed class WorkHandler : IJobHandler<Work>
{
    public Task HandleAsync(Work message, CancellationToken cancellationToken) => Task.CompletedTask;
}
CS
)
  fi

  mkdir "$app"
  cat > "$app/App.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    $references
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="11.0.0" />
  </ItemGroup>
</Project>
XML
  cat > "$app/Program.cs" <<CS
using Microsoft.Extensions.DependencyInjection;
using Warp.Core.Handlers;

await using var provider = new ServiceCollection()
    .AddWarpMediator()
    .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
await using var scope = provider.CreateAsyncScope();

var answer = await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new Ping());
if (answer != "pong")
{
    throw new InvalidOperationException(\$"Unexpected answer: {answer}");
}

var unexpected = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
    .Select(x => Path.GetFileNameWithoutExtension(x))
    .Where(x => x == "Warp.Core" || x.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
    .ToList();
if (!$allow_core && unexpected.Count > 0)
{
    throw new InvalidOperationException(\$"Not expected beside the mediator: {string.Join(", ", unexpected)}");
}

$job_check
Console.WriteLine(answer);

public sealed class Ping : IRequest<string>;

public sealed class PingHandler : IRequestHandler<Ping, string>
{
    public Task<string> HandleAsync(Ping request, CancellationToken cancellationToken) => Task.FromResult("pong");
}

$job_types
CS

  for framework in net10.0 net11.0; do
    echo "== $name ($framework)"
    (cd "$app" && dotnet run --framework "$framework")
  done
}

check mediator-only false Moberg.Warp.Mediator
check core-only true Moberg.Warp.Core
check worker-only true Moberg.Warp.Worker
check core-and-mediator true Moberg.Warp.Core Moberg.Warp.Mediator

echo "Moberg.Warp.Mediator $version: every application built and ran."
