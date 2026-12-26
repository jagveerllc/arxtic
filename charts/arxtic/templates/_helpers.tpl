{{/* What is Arxtic's own in the shared templates (_common.tpl). */}}

{{- define "arxtic.own.secretKeys" -}}
{{- $c := .Values.config }}
{{- $sources := $c.sources | default dict }}
{{- $email := dig "inboundEmail" "format" "" $sources }}
{{- $app := not (empty (dig "app" "appId" "" $c.github)) }}
{{- $retrieval := $c.retrieval | default dict }}
- { key: collab-internal-secret, setting: Collab__InternalSecret, needed: true, generated: 48 }
- { key: collab-token-secret, setting: Collab__TokenSecret, needed: true, generated: 48 }
- key: retrieval-api-key
  setting: Retrieval__ApiKey
  needed: {{ and $retrieval.enabled (eq ($retrieval.provider | default "") "gemini") (ne $c.ai.provider "gemini") | default false }}
  by: config.retrieval.provider
- { key: github-app-client-secret, setting: GitHub__App__ClientSecret, needed: {{ $app }}, by: config.github.app }
- { key: github-app-private-key, setting: GitHub__App__PrivateKey, needed: {{ $app }}, by: config.github.app }
- { key: github-app-webhook-secret, setting: GitHub__App__WebhookSecret, needed: {{ $app }}, by: config.github.app }
{{- range $name := list "google" "notion" "slack" "linear" }}
- key: {{ $name }}-client-secret
  setting: Sources__{{ title $name }}__ClientSecret
  needed: {{ not (empty (dig $name "clientId" "" $sources)) }}
  by: config.sources.{{ $name }}.clientId
{{- end }}
- { key: slack-signing-secret, setting: Sources__Slack__SigningSecret, needed: false }
- { key: inbound-email-secret, setting: Sources__InboundEmail__Secret, needed: {{ has $email (list "postmark" "mime") }}, by: config.sources.inboundEmail.format }
- key: inbound-email-mailgun-signing-key
  setting: Sources__InboundEmail__MailgunSigningKey
  needed: {{ eq $email "mailgun" }}
  by: config.sources.inboundEmail.format
{{- if eq $c.storage.provider "s3" }}
- key: storage-s3-secret-access-key
  setting: Storage__S3__SecretAccessKey
  needed: {{ not (empty (dig "s3" "accessKeyId" "" $c.storage)) }}
  by: config.storage.s3.accessKeyId
{{- end }}
{{- end }}

{{- define "arxtic.own.env" -}}
{{- $c := .root.Values.config }}
- name: Collab__Url
  value: {{ $c.collab.url | default (include "arxtic.serviceUrl" (list .root "collab-internal" 8081)) | quote }}
{{- range $section := splitList " " "retrieval github files public embeds telemetry documents storage worker sources tools assistant answers liveSections channels archives api" }}
{{- include "arxtic.setting" (dict "name" (title $section) "value" (index $c $section)) }}
{{- end }}
{{- end }}

{{- define "arxtic.own.settings" -}}
{{- end }}

{{- define "arxtic.own.frontendEnv" -}}
{{- $collab := .Values.frontend.collabUpstream }}
{{- if and (not $collab) .Values.collab.enabled (include "arxtic.frontendProxies" .) }}
{{- $collab = include "arxtic.serviceUrl" (list . "collab" 8080) }}
{{- end }}
- name: COLLAB_UPSTREAM
  value: {{ $collab | quote }}
- name: NGINX_API_MAX_BODY_SIZE
  value: {{ .Values.frontend.apiMaxBodySize | quote }}
- name: NGINX_HOOKS_MAX_BODY_SIZE
  value: {{ .Values.frontend.hooksMaxBodySize | quote }}
- name: NGINX_ARCHIVE_MAX_BODY_SIZE
  value: {{ .Values.frontend.archiveMaxBodySize | quote }}
- name: NGINX_COLLAB_MAX_CONNECTIONS_PER_IP
  value: {{ .Values.frontend.collabMaxConnectionsPerIp | quote }}
{{- end }}

{{- define "arxtic.own.routes" -}}
{{- if .Values.collab.enabled }}
- { path: /collab, exact: true, service: collab, port: 8080 }
{{- end }}
{{- end }}

{{/*
A Kubernetes memory quantity in bytes (plain, or with a k, M, G, T, Ki, Mi, Gi
or Ti suffix), or nothing for any other form or no value.
*/}}
{{- define "arxtic.memoryBytes" -}}
{{- $q := toString (. | default "") }}
{{- $pattern := "^([0-9]+(\\.[0-9]+)?)(Ki|Mi|Gi|Ti|k|M|G|T)?$" }}
{{- if regexMatch $pattern $q }}
{{- $units := dict "" 1.0 "k" 1e3 "M" 1e6 "G" 1e9 "T" 1e12 "Ki" 1024.0 "Mi" 1048576.0 "Gi" 1073741824.0 "Ti" 1099511627776.0 }}
{{- $number := float64 (regexReplaceAll $pattern $q "${1}") }}
{{- printf "%.0f" (mulf $number (get $units (regexReplaceAll $pattern $q "${3}"))) }}
{{- end }}
{{- end }}

{{- define "arxtic.own.hosts" -}}
{{- end }}
