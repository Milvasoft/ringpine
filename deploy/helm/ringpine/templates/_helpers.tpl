{{- define "rp.name" -}}{{ if contains .Chart.Name .Release.Name }}{{ .Release.Name | trunc 40 | trimSuffix "-" }}{{ else }}{{ printf "%s-%s" .Release.Name .Chart.Name | trunc 40 | trimSuffix "-" }}{{ end }}{{- end }}
{{- define "rp.secret" -}}{{ .Values.existingSecret | default (include "rp.name" .) }}{{- end }}
{{- define "rp.clustered" -}}{{ if and .Values.database.enabled (gt (mul (int .Values.database.shards) (int .Values.database.replicas)) 1) }}yes{{ end }}{{- end }}

{{- define "rp.select" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "rp.labels" -}}
{{ include "rp.select" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end }}

{{- define "rp.dbhost" -}}{{ $n := include "rp.name" .root }}{{ printf "%s-database-%d-%d.%s-database.%s.svc.%s" $n .shard .replica $n .root.Release.Namespace .root.Values.clusterDomain }}{{- end }}

{{- define "rp.dburl" -}}
{{- if not .Values.database.enabled }}{{ required "database.url is needed when database.enabled is false" .Values.database.url }}
{{- else }}
{{- $shards := list }}
{{- range $s := until (int .Values.database.shards) }}
{{- $hosts := list }}
{{- range $r := until (int $.Values.database.replicas) }}{{ $hosts = append $hosts (printf "http://%s:8123" (include "rp.dbhost" (dict "root" $ "shard" $s "replica" $r))) }}{{ end }}
{{- $shards = append $shards (join "," $hosts) }}
{{- end }}
{{- join ";" $shards }}
{{- end }}
{{- end }}

{{- define "rp.env" -}}
- name: {{ .name }}
  valueFrom: { secretKeyRef: { name: {{ include "rp.secret" .root }}, key: {{ .key }}{{ if .optional }}, optional: true{{ end }} } }
{{- end }}

{{- define "rp.restricted" -}}
allowPrivilegeEscalation: false
capabilities: { drop: [ALL] }
{{- end }}
