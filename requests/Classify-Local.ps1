# Run locally after starting LlmOrchestrator in Development. Never print the key.
param([string]$Text='Преподаватель понятно объясняет материал, а практические занятия помогают закрепить полученные знания.')
$ErrorActionPreference='Stop'
[xml]$project=Get-Content "$PSScriptRoot/../services/LlmOrchestrator/LlmOrchestrator.csproj" -Raw
$id=$project.Project.PropertyGroup.UserSecretsId
$key=$env:LlmInternal__Key
if(!$key){
    $settings=Get-Content "$env:APPDATA/Microsoft/UserSecrets/$id/secrets.json" -Raw | ConvertFrom-Json
    $key=$settings.'LlmInternal:Key'
}
if(!$key){throw 'Configure LlmInternal:Key in User Secrets first.'}
$body=[Text.Encoding]::UTF8.GetBytes((@{text=$Text}|ConvertTo-Json -Compress))
Invoke-RestMethod -Uri 'http://127.0.0.1:5138/api/internal/llm/classify' -Method Post `
    -Headers @{'X-Internal-Key'=$key} -ContentType 'application/json; charset=utf-8' `
    -Body $body -TimeoutSec 135 -MaximumRedirection 0
