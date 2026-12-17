#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$Exe = (Join-Path $PSScriptRoot 'dist\LanBridge.exe'),
    [ValidateRange(1024,65535)][int]$UdpPort = 39100,
    [ValidateRange(1024,65535)][int]$ControlPort = 39100,
    [ValidateRange(1024,65535)][int]$FilePort = 39101,
    [string]$Subnet = '192.168.31.0/24'
)

$ErrorActionPreference = 'Stop'
if ($ControlPort -eq $FilePort) { throw 'The two TCP ports must be different.' }
$parts = $Subnet.Split('/')
$address = $null
$prefix = 0
if ($parts.Length -ne 2 -or
    -not [System.Net.IPAddress]::TryParse($parts[0], [ref]$address) -or
    $address.AddressFamily -ne 'InterNetwork' -or
    -not [int]::TryParse($parts[1], [ref]$prefix) -or $prefix -gt 30) {
    throw 'Subnet must be a private IPv4 CIDR, such as 192.168.31.0/24.'
}
$octets = $address.GetAddressBytes()
if (-not (($octets[0] -eq 10 -and $prefix -ge 8) -or
    ($octets[0] -eq 172 -and $octets[1] -ge 16 -and $octets[1] -le 31 -and $prefix -ge 12) -or
    ($octets[0] -eq 192 -and $octets[1] -eq 168 -and $prefix -ge 16))) {
    throw 'Only private IPv4 subnets are allowed.'
}
$program = (Resolve-Path -LiteralPath $Exe).Path
$rules = @(
    @{ Name = 'LanBridge-Discovery'; Protocol = 'UDP'; LocalPort = $UdpPort },
    @{ Name = 'LanBridge-Control'; Protocol = 'TCP'; LocalPort = $ControlPort },
    @{ Name = 'LanBridge-Transfer'; Protocol = 'TCP'; LocalPort = $FilePort }
)
foreach ($rule in $rules) {
    $existing = Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue
    if ($existing) {
        Remove-NetFirewallRule -Name $rule.Name
    }
    $options = @{
        Program = $program
        DisplayName = $rule.Name
        Direction = 'Inbound'
        Action = 'Allow'
        Profile = 'Private'
        RemoteAddress = $Subnet
        EdgeTraversalPolicy = 'Block'
    }
    New-NetFirewallRule @options @rule | Out-Null
}
Write-Host "Installed three Private-profile firewall rules scoped to $Subnet."
