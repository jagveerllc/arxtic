#!/usr/bin/env bash
# What Arxtic's chart must do: the checks that every app has (checks.sh), then its own.
# shellcheck source=charts/arxtic/ci/checks.sh
. "$(dirname "${BASH_SOURCE[0]}")/checks.sh"

echo "# Arxtic's own settings"

# shellcheck disable=SC2016 # Kubernetes would expand it, not this shell.
own=$(deployment worker --set config.ai.thinkingLevel=low --set-json 'config.liveSections={"debounceSeconds": 0, "autoDeleteThreshold": 0.25}' \
  --set config.answers.enabled=false,config.archives.maxImportBytes=2147483648 --set 'config.sources.webPage.userAgent=Bot $(HOME)')
# shellcheck disable=SC2016
expect_has "text, 0, fractions, false and large numbers reach the worker whole" "$own" \
  "name: Ai__ThinkingLevel" "name: LiveSections__DebounceSeconds" 'value: "0"' "name: LiveSections__AutoDeleteThreshold" 'value: "0.25"' \
  "name: Answers__Enabled" 'value: "false"' "name: Archives__MaxImportBytes" 'value: "2147483648"' 'value: "Bot $$(HOME)"'
expect_lacks "what is left out keeps the app's default" "$own" Documents__ Retrieval__Enabled Telemetry__
for section in ai github sources storage documents liveSections assistant answers tools archives files public embeds worker telemetry retrieval; do
  expect_refused "config.$section has no other settings" "additional properties 'unknown' not allowed" --set "config.$section.unknown=x"
done
while read -r description path value; do
  expect_refused "${description//_/ } is refused" "/${path//./\/}" --set "$path=$value"
done <<'VALUES'
a_check_interval_nobody_offers config.sources.minCheckInterval Manual
a_page_size_under_64_KiB config.sources.webPage.maxBytes 1000
an_address_without_{token} config.sources.inboundEmail.addressTemplate inbox@example.org
an_unknown_store config.storage.provider filesystem
more_than_40_edits_a_run config.liveSections.maxEditsPerRun 41
credentials_in_the_collector's_address config.telemetry.otlpEndpoint http://user:secret@collector:4317
VALUES
for provider in s3 gcs; do expect_refused "$provider needs a bucket" "/config/storage" --set "config.storage.provider=$provider"; done

echo "# Sources and their secrets"

app_id=(--set-string config.github.app.appId=1001 --set "config.github.app.slug=arxtic-x,config.github.app.clientId=Iv1.x")
expect_refused "the GitHub App has three settings" "/config/github/app" --set config.github.app.slug=arxtic-x
expect_refused "...and three secrets" "config.github.app needs secrets.githubAppClientSecret" "${app_id[@]}"
for name in Google Notion Slack Linear; do
  expect_secret "${name,,}-client-secret" "Sources__${name}__ClientSecret" --set "config.sources.${name,,}.clientId=c"
done
mail() { echo "config.sources.inboundEmail={\"format\": \"$1\", \"addressTemplate\": \"{token}@in.example.org\"}"; }
expect_secret inbound-email-secret Sources__InboundEmail__Secret --set-json "$(mail mime)"
expect_secret inbound-email-mailgun-signing-key Sources__InboundEmail__MailgunSigningKey --set-json "$(mail mailgun)"
expect_secret storage-s3-secret-access-key Storage__S3__SecretAccessKey --set config.storage.provider=s3,config.storage.s3.bucket=files,config.storage.s3.accessKeyId=AKID
expect_secret retrieval-api-key Retrieval__ApiKey --set config.retrieval.enabled=true,config.retrieval.provider=gemini,config.retrieval.model=m
connected=$(render -f "$ci/sources-values.yaml")
for part in backend worker; do
  expect_has "all of them reach the $part" "$(doc Deployment "t-arxtic-$part" <<<"$connected")" 'value: "1001"' "key: github-app-private-key" \
    "key: github-app-webhook-secret" "key: slack-signing-secret" "name: Sources__InboundEmail__AddressTemplate" "name: Commerce__Resources__Assistant"
done

echo "# Collab"

collab=$(doc Deployment t-arxtic-collab <<<"$default")
expect_has "there is one collab pod, and never two at once" "$collab" "replicas: 1" "type: Recreate" "containerPort: 8080" "containerPort: 8081"
expect_has "it shares the database and two secrets with the API" "$collab" 'value: "t-arxtic-postgresql.ns.svc.cluster.local"' "key: database-password" \
  "key: collab-internal-secret" "key: collab-token-secret" "name: t-arxtic"
expect_lacks "...which it needs" "$(grep -A5 -- "name: Collab__" <<<"$collab")" "optional: true"
secrets=$(awk '/^  (collab-internal-secret|collab-token-secret|signing-secret): / { print $2 }' <<<"$secret" | sort -u | wc -l)
expect_same "...each its own" 3 "$((secrets))"
expect_has "its connections are its own" "$(variable collab Database__MaxPoolSize -f "$ci/hosted-values.yaml" --set collab.maxPoolSize=2)" 'value: "2"'
expect_has "...apart from the API's" "$(setting Database__MaxPoolSize -f "$ci/hosted-values.yaml" --set collab.maxPoolSize=2)" 'value: "4"'
expect_has "its settings are named as the app names them" \
  "$(deployment collab --set-json 'collab.settings={"saveDebounceMs":1500,"versionIdleMinutes":2.5}' --set collab.logLevel=Debug)" \
  "name: Collab__SaveDebounceMs" 'value: "1500"' 'value: "2.5"' "name: Logging__Level" 'value: "Debug"'
expect_refused "...and there are no others" "additional properties 'port' not allowed" --set collab.settings.port=1
expect_refused "...nor replicas" "additional properties 'replicaCount' not allowed" --set collab.replicaCount=2
expect_has "people reach /collab exactly" "$via_ingress" "/collab exact collab"
expect_lacks "...never the internal API" "$via_ingress" /internal
# Every Service with the internal port that isn't of the default type.
exposed() {
  awk 'BEGIN { RS = "---" } /\nkind: Service\n/ && /port: 8081/ && /\n  type: / && !/\n  type: ClusterIP/ { print "exposed" }'
}
for type in ClusterIP NodePort LoadBalancer; do
  services=$(rendered --set "collab.service.type=$type")
  expect_has "with $type /collab is on a Service" "$(doc Service t-arxtic-collab <<<"$services")" "type: $type" "port: 8080"
  expect_lacks "...without the internal API" "$(doc Service t-arxtic-collab <<<"$services")" 8081
  expect_same "...which only the cluster reaches" "" "$(exposed <<<"$services")"
done
expect_has "the API and the worker call the internal one" "$(setting Collab__Url)$(variable worker Collab__Url)" 'value: "http://t-arxtic-collab-internal.ns.svc.cluster.local:8081"'
elsewhere=(--set "collab.enabled=false,config.collab.url=http://collab.docs.svc:8080")
expect_has "...or the one that you run" "$(setting Collab__Url "${elsewhere[@]}")" 'value: "http://collab.docs.svc:8080"'
expect_lacks "...instead of the chart's" "$(rendered -f "$ci/ingress-values.yaml" "${elsewhere[@]}")" "name: t-arxtic-collab" "path: /collab" "component: collab"
expect_refused "...whose address it needs" "requires config.collab.url" --set collab.enabled=false

policies=$(doc NetworkPolicy t-arxtic-collab <<<"$ingress")
public_rule=$(awk '/port: 8080/ { on = 1 } /port: 8081/ { on = 0 } on' <<<"$policies")
internal_rule=$(awk '/port: 8081/ { on = 1 } /^  egress:/ { on = 0 } on' <<<"$policies")
expect_has "a network policy opens /collab to the proxies in front and the web app" "$public_rule" "kubernetes.io/metadata.name: ingress-nginx" "component: frontend"
expect_lacks "...not to the API or the worker" "$public_rule" "component: backend" "component: worker"
alone=$(awk '/port: 8080/ { on = 1 } /port: 8081/ { on = 0 } on' <<<"$(policy collab)")
expect_has "...to the web app alone when nothing is in front" "$alone" "from:" "component: frontend"
expect_lacks "...with nobody else" "$alone" namespaceSelector "component: backend"
expect_lacks "...and to all when an Ingress is and names nobody" \
  "$(awk '/port: 8080/ { on = 1 } /port: 8081/ { on = 0 } on' <<<"$(policy collab --set 'ingress.enabled=true,ingress.hosts={a.example.org}')")" "from:"
expect_has "...the internal API to those" "$internal_rule" "component: backend" "component: worker"
expect_lacks "...and nobody else" "$internal_rule" "component: frontend" ingress-nginx "component: test"
expect_lacks "it reaches nothing outside" "$policies" ipBlock
expect_has "...only the database" "$policies" "component: postgresql" "port: 5432"
expect_has "...which accepts it" "$(doc NetworkPolicy t-arxtic-postgresql-collab <<<"$ingress")" "policyTypes: [Ingress]" "component: collab" "port: 5432"
for part in backend worker; do
  expect_has "the $part may call it" "$(doc NetworkPolicy "t-arxtic-$part-collab" <<<"$ingress")" "component: collab" "port: 8081"
done

echo "# Memory"

expect_refused "collab's limit holds its conversion threads" "below the 1920Mi collab needs" --set-json 'collab.settings={"conversionThreads":4}'
expect_has "...when it is large enough" "$(deployment collab --set-json 'collab.settings={"conversionThreads":4}' --set collab.resources.limits.memory=2Gi)" "memory: 2Gi"
expect_refused "...in any unit" "below the 1344Mi" --set collab.resources.limits.memory=1G
pdf="must hold config.sources.pdf.maxMemoryBytes x maxConcurrentExtractions"
two=(--set config.sources.pdf.maxConcurrentExtractions=2)
expect_refused "the API's limit holds the PDFs that it reads at once" "backend.resources.limits.memory (1Gi) $pdf (1024 MiB)" "${two[@]}"
expect_refused "...and the worker's" "worker.resources.limits.memory (1G) $pdf (768 MiB)" \
  --set worker.resources.limits.memory=1G,config.sources.pdf.maxMemoryBytes=805306368,backend.resources.limits.memory=2Gi
expect_has "...when they are large enough" "$(deployment worker "${two[@]}" --set backend.resources.limits.memory=1280Mi,worker.resources.limits.memory=1.25Gi)" "memory: 1.25Gi"
expect_has "...or PDFs are read in the server itself" "$(deployment backend "${two[@]}" --set config.sources.pdf.isolation=None)" "memory: 1Gi"

echo "# Telemetry and the web app"

for part in backend worker collab; do
  expect_has "the $part sends traces to your collector" "$(doc Deployment "t-arxtic-$part" <<<"$connected")" \
    "name: Telemetry__OtlpEndpoint" '"http://otel-collector.observability:4318"' '"HttpProtobuf"'
done
expect_has "...under your name" "$(doc Deployment t-arxtic-worker <<<"$connected")" 'value: "arxtic-eu"' 'value: "0.25"'
expect_lacks "...collab under its own" "$(doc Deployment t-arxtic-collab <<<"$connected")" Telemetry__ServiceName
expect_lacks "...and nobody by default" "$default" Telemetry__
expect_has "without an entrance the web app passes /collab on" "$(variable frontend COLLAB_UPSTREAM)" 'value: "http://t-arxtic-collab.ns.svc.cluster.local:8080"'
expect_has "...and with one it doesn't" "$(variable frontend COLLAB_UPSTREAM -f "$ci/ingress-values.yaml")" 'value: ""'
while read -r variable value given other; do
  expect_has "$variable is $given" "$(variable frontend "$variable")" "value: \"$given\""
  expect_has "...or frontend.$value" "$(variable frontend "$variable" --set "frontend.$value=$other")" "value: \"$other\""
  expect_refused "...in nginx's words" "/frontend/$value" --set "frontend.$value=lots"
done <<'LIMITS'
NGINX_API_MAX_BODY_SIZE apiMaxBodySize 16m 64m
NGINX_HOOKS_MAX_BODY_SIZE hooksMaxBodySize 16m 32m
NGINX_ARCHIVE_MAX_BODY_SIZE archiveMaxBodySize 101m 600m
NGINX_COLLAB_MAX_CONNECTIONS_PER_IP collabMaxConnectionsPerIp 50 200
LIMITS

finish
