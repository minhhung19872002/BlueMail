<#
.SYNOPSIS
  Limits a BlueMail migration app (Microsoft Entra app, docs/02 section 8) to chosen mailboxes with Exchange Online
  RBAC for Applications, proves the limit, or removes it again.

.DESCRIPTION
  Run by an Exchange administrator (Global Administrator or Exchange Administrator; Exchange shows the RBAC cmdlets
  only to them). Needs the ExchangeOnlineManagement module:
      Install-Module ExchangeOnlineManagement -Scope CurrentUser

  Apply (before anyone grants Mail.* permissions to the app; with RBAC for Applications the app gets NO tenant-wide
  Mail/Calendars/Contacts/MailboxSettings permission in Entra, only User.Read.All there):
      ./m365-migration-scope.ps1 -AppId <application id> -SpObjectId <enterprise app object id> -Mailboxes a@x.com,b@x.com

  Remove (when the migration is over):
      ./m365-migration-scope.ps1 -AppId <application id> -SpObjectId <enterprise app object id> -Remove

  Prints no mail content; mailbox addresses only as "mailbox n". The last line is "RESULT scope_ok=True|False" (apply) or
  "RESULT removed=True|False" (remove). Stop if scope_ok is not True: the app would read more than the chosen mailboxes.

.PARAMETER Admin
  The administrator's sign-in name: opens a browser sign-in for it. Without it, a device code is printed (15 minutes).
#>
param(
    [Parameter(Mandatory)] [string] $AppId,
    [Parameter(Mandatory)] [string] $SpObjectId,
    [string[]] $Mailboxes = @(),
    [string] $Name = "BlueMail migration",
    [string] $Admin = "",
    [int] $OthersToCheck = 5,
    [switch] $Remove
)
$ErrorActionPreference = 'Stop'
$Roles = 'Application Mail.Read', 'Application Calendars.Read', 'Application Contacts.Read', 'Application MailboxSettings.Read'
$ScopeName = "$Name - source mailboxes"

Import-Module ExchangeOnlineManagement
if ($Admin) { Connect-ExchangeOnline -UserPrincipalName $Admin -ShowBanner:$false } else { Connect-ExchangeOnline -Device -ShowBanner:$false }
try {
    if (-not (Get-Command New-ManagementScope -ErrorAction SilentlyContinue)) {
        throw "This account cannot manage Exchange roles (needs Global Administrator or Exchange Administrator)."
    }

    if ($Remove) {
        foreach ($role in $Roles) {
            $assignment = "$Name " + $role.Replace('Application ', '')
            if (Get-ManagementRoleAssignment -Identity $assignment -ErrorAction SilentlyContinue) {
                Remove-ManagementRoleAssignment -Identity $assignment -Confirm:$false
            }
        }
        if (Get-ManagementScope -Identity $ScopeName -ErrorAction SilentlyContinue) { Remove-ManagementScope -Identity $ScopeName -Confirm:$false }
        if (Get-ServicePrincipal -Identity $SpObjectId -ErrorAction SilentlyContinue) { Remove-ServicePrincipal -Identity $SpObjectId -Confirm:$false }
        $left = @(Get-ManagementRoleAssignment -RoleAssignee $SpObjectId -ErrorAction SilentlyContinue).Count +
                @(Get-ManagementScope -Identity $ScopeName -ErrorAction SilentlyContinue).Count +
                @(Get-ServicePrincipal -Identity $SpObjectId -ErrorAction SilentlyContinue).Count
        Write-Output ("RESULT removed=" + ($left -eq 0))
        return
    }

    if ($Mailboxes.Count -eq 0) { throw "Give -Mailboxes (the source mailboxes the app may read)." }
    $smtp = foreach ($m in $Mailboxes) { (Get-EXOMailbox -Identity $m).PrimarySmtpAddress.ToString() }
    Write-Output ("source mailboxes found: " + @($smtp).Count)

    if (-not (Get-ServicePrincipal -Identity $SpObjectId -ErrorAction SilentlyContinue)) {
        New-ServicePrincipal -AppId $AppId -ObjectId $SpObjectId -DisplayName $Name | Out-Null
    }
    $filter = (@($smtp) | ForEach-Object { "(PrimarySmtpAddress -eq '$_')" }) -join ' -or '
    if (Get-ManagementScope -Identity $ScopeName -ErrorAction SilentlyContinue) {
        Set-ManagementScope -Identity $ScopeName -RecipientRestrictionFilter $filter
    } else {
        New-ManagementScope -Name $ScopeName -RecipientRestrictionFilter $filter | Out-Null
    }
    foreach ($role in $Roles) {
        $assignment = "$Name " + $role.Replace('Application ', '')
        if (-not (Get-ManagementRoleAssignment -Identity $assignment -ErrorAction SilentlyContinue)) {
            New-ManagementRoleAssignment -Name $assignment -App $SpObjectId -Role $role -CustomResourceScope $ScopeName | Out-Null
        }
    }
    Write-Output ("roles assigned: " + $Roles.Count)

    # The proof: every role in scope for each source mailbox, none for other mailboxes. Exchange may take up to two hours
    # to apply new assignments to Graph; Test-ServicePrincipalAuthorization reads the assignments themselves.
    $ok = $true
    $n = 0
    foreach ($s in $smtp) {
        $n++
        $r = @(Test-ServicePrincipalAuthorization -Identity $SpObjectId -Resource $s)
        $inScope = @($r | Where-Object { $_.InScope }).Count
        Write-Output "mailbox $n (source): roles in scope $inScope of $($Roles.Count)"
        if ($inScope -lt $Roles.Count) { $ok = $false }
    }
    $others = Get-EXOMailbox -ResultSize ($OthersToCheck + @($smtp).Count) -RecipientTypeDetails UserMailbox, SharedMailbox |
        Where-Object { $smtp -notcontains $_.PrimarySmtpAddress.ToString() } | Select-Object -First $OthersToCheck
    $checked = 0
    foreach ($o in $others) {
        $checked++
        $r = @(Test-ServicePrincipalAuthorization -Identity $SpObjectId -Resource $o.PrimarySmtpAddress.ToString())
        $inScope = @($r | Where-Object { $_.InScope }).Count
        Write-Output "other mailbox $checked ($($o.RecipientTypeDetails)): roles in scope $inScope"
        if ($inScope -gt 0) { $ok = $false }
    }
    Write-Output ("RESULT scope_ok=" + ($ok -and $checked -gt 0))
}
finally {
    Disconnect-ExchangeOnline -Confirm:$false
}
