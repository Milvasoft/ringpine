#!/bin/bash
# Yayındaki paketleri denemek: paketleri kaynak koddan değil genel depolardan kurar, sonra try-install.sh ile
# yeni bir sunucuya aynı deneme programlarını çalıştırır.
#   tools/try-registry.sh SÜRÜM ad...      Adlar: serilog mel nlog node pino winston python go java log4j2 php ruby rust
set -e
cd "$(dirname "$0")/.."
R=$(pwd -W 2>/dev/null || pwd); V=$1; shift; S=$R/.dev/registry
export MSYS_NO_PATHCONV=1
rm -rf .dev/registry; mkdir -p .dev/registry; cp -r sdks/e2e .dev/registry/
has() { local n; for n in "$@"; do [[ " $ALL " == *" $n "* ]] && return 0; done; return 1; }; ALL="$*"
if has serilog mel nlog; then
  mkdir -p "$S/dotnet/e2e"; cp sdks/dotnet/e2e/Program.cs "$S/dotnet/e2e/"
  echo '<Project/>' | tee "$S/Directory.Build.props" "$S/Directory.Build.targets" "$S/Directory.Packages.props" >/dev/null
  sed -E "s#<ProjectReference Include=\"[^\"]*Serilog.csproj\" />#<PackageReference Include=\"Ringpine.Serilog\" Version=\"$V\" />#; s#<ProjectReference Include=\"[^\"]*MEL.csproj\" />#<PackageReference Include=\"Ringpine.Extensions.Logging\" Version=\"$V\" /><PackageReference Include=\"Microsoft.Extensions.DependencyInjection\" Version=\"10.0.0\" />#; s#<ProjectReference Include=\"[^\"]*NLog.csproj\" />#<PackageReference Include=\"Ringpine.NLog\" Version=\"$V\" />#; s#</PropertyGroup>#<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>#" sdks/dotnet/e2e/e2e.csproj > "$S/dotnet/e2e/e2e.csproj"
  dotnet build "$S/dotnet/e2e/e2e.csproj" --no-http-cache 2>/dev/null || dotnet build "$S/dotnet/e2e/e2e.csproj"
fi
if has node pino winston; then
  mkdir -p "$S/node"; echo '{"private":true,"type":"module"}' > "$S/node/package.json"
  sed "s#'./index.js'#'@milvasoft/ringpine-node'#; s#'./winston.js'#'@milvasoft/ringpine-node/winston'#; s#new URL('./pino.js', import.meta.url).href#'@milvasoft/ringpine-node/pino'#" sdks/node/e2e.mjs > "$S/node/e2e.mjs"
  (cd "$S/node" && npm install --no-audit --no-fund "@milvasoft/ringpine-node@$V" pino@9 pino-abstract-transport@2 winston@3 winston-transport@4)
fi
if has python; then python -m pip install -q --no-cache-dir --target "$S/python" "ringpine-client==$V"; cp sdks/python/e2e.py "$S/python/"; fi
if has go; then mkdir -p "$S/go" .dev/bin; cp sdks/go/e2e/main.go "$S/go/" 2>/dev/null || cp sdks/go/cmd/e2e/main.go "$S/go/"; (cd "$S/go" && go mod init try && go get "github.com/Milvasoft/ringpine/sdks/go@v$V" && go mod tidy && go build -o "$S/.dev/bin/e2e-go$(go env GOEXE)" .); fi
if has php; then
  mkdir -p "$S/php"; cp sdks/php/e2e.php "$S/php/"; echo '{}' > "$S/php/composer.json"
  docker run --rm -v "$S/php:/app" -w /app composer:2 composer require --ignore-platform-reqs --no-cache --no-interaction "milvasoft/ringpine:$V"
fi
if has ruby; then
  mkdir -p "$S/ruby/gems"; docker run --rm -v "$S/ruby:/app" ruby:3.3-slim gem install ringpine-client -v "$V" --no-document --install-dir /app/gems
  sed "s#require_relative \"lib/ringpine_client\"#Gem.use_paths('/app/gems'); require 'ringpine_client'#" sdks/ruby/e2e.rb > "$S/ruby/e2e.rb"
fi
if has rust; then
  mkdir -p "$S/rust/examples" "$S/rust/src"; cp sdks/rust/examples/e2e.rs "$S/rust/examples/"; touch "$S/rust/src/lib.rs"
  { printf '[package]\nname = "try"\nversion = "0.0.0"\nedition = "2021"\n[workspace]\n[dependencies]\nringpine-client = "=%s"\ntracing-subscriber = "0.3"\n' "$V"; sed -n '/^\[dev-dependencies\]/,/^$/p' sdks/rust/Cargo.toml; } > "$S/rust/Cargo.toml"
  (cd "$S/rust" && cargo build --example e2e)
fi
if has java log4j2; then
  mkdir -p "$S/java/target/classes"; J=$(find sdks/java/src -path '*e2e*' -name Main.java)
  printf '<project xmlns="http://maven.apache.org/POM/4.0.0"><modelVersion>4.0.0</modelVersion><groupId>try</groupId><artifactId>try</artifactId><version>1</version><dependencies><dependency><groupId>com.milvasoft</groupId><artifactId>ringpine-client</artifactId><version>%s</version></dependency><dependency><groupId>ch.qos.logback</groupId><artifactId>logback-classic</artifactId><version>1.5.12</version></dependency><dependency><groupId>org.apache.logging.log4j</groupId><artifactId>log4j-core</artifactId><version>2.24.1</version></dependency></dependencies></project>' "$V" > "$S/java/pom.xml"
  docker run --rm -v "$S/java:/app" -w /app maven:3-eclipse-temurin-17 mvn -q dependency:copy-dependencies -DoutputDirectory=/app/target/dependency
  javac -d "$S/java/target/classes" -cp "$S/java/target/dependency/*" "$J"
fi
unset MSYS_NO_PATHCONV
SDKS_DIR=$S/ tools/try-install.sh "$@"
rm -rf .dev/registry
