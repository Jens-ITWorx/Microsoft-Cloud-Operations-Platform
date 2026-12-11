Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Operations = @(
    [pscustomobject]@{ code = 'ExchangeOnline.Diagnostics.V1'; version = 1; provider = 'exchange' },
    [pscustomobject]@{ code = 'ExchangeOnline.Mailbox.Inventory.V1'; version = 1; provider = 'exchange' },
    [pscustomobject]@{ code = 'ExchangeOnline.Mailbox.Refresh.V1'; version = 1; provider = 'exchange' },
    [pscustomobject]@{ code = 'ExchangeOnline.Mailbox.Action.V1'; version = 1; provider = 'exchange' },
    [pscustomobject]@{ code = 'ExchangeOnline.Collaboration.Inventory.V1'; version = 1; provider = 'exchange' }
)
$script:ActionCodes = @(
    'ACT-MBX-001', 'ACT-MBX-002', 'ACT-MBX-003', 'ACT-MBX-004', 'ACT-MBX-005',
    'ACT-MBX-006', 'ACT-MBX-007', 'ACT-MBX-008', 'ACT-MBX-009', 'ACT-MBX-010'
)
# Begrenzingen van de inventorycontracten. Ze staan hier één keer zodat de
# pagina-afhandeling en de bovengrens van de opgehaalde set niet uit elkaar
# kunnen lopen.
$script:MaximumInventoryPageSize = 100
$script:MaximumInventoryOffset = 10000
$script:ImportedCommands = @(
    'Get-EXOMailbox',
    'Get-EXOMailboxStatistics',
    'Get-EXOMailboxPermission',
    'Get-RecipientPermission',
    'Get-Recipient',
    'Get-MailboxAutoReplyConfiguration',
    'Get-ManagementRoleAssignment',
    'Get-AcceptedDomain',
    'Get-TransportRule',
    'Get-InboundConnector',
    'Get-OutboundConnector',
    'Get-DkimSigningConfig',
    'Add-MailboxPermission',
    'Remove-MailboxPermission',
    'Add-RecipientPermission',
    'Remove-RecipientPermission',
    'Set-Mailbox'
)

function Get-McopExchangeOperationCatalog {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param()

    @($script:Operations)
}

function Test-McopExchangeParameters {
    param(
        [Parameter(Mandatory)]
        [string] $OperationCode,
        [Parameter(Mandatory)]
        [hashtable] $Parameters
    )

    $allowed = switch ($OperationCode) {
        'ExchangeOnline.Diagnostics.V1' { @() }
        'ExchangeOnline.Mailbox.Inventory.V1' { @('mode', 'continuation', 'pageSize') }
        'ExchangeOnline.Mailbox.Refresh.V1' { @('externalId') }
        'ExchangeOnline.Collaboration.Inventory.V1' { @('scope', 'continuation', 'pageSize') }
        'ExchangeOnline.Mailbox.Action.V1' {
            @(
                'actionCode', 'targetExternalId', 'targetObjectType',
                'expectedProviderVersion', 'idempotencyKey', 'reason',
                'trusteeExternalId', 'trusteeObjectType', 'autoMapping',
                'smtpAddress', 'offboardingAuthorized'
            )
        }
    }
    $unexpected = @($Parameters.Keys | Where-Object { $_ -notin $allowed })
    if ($unexpected.Count -gt 0) {
        throw [System.ArgumentException]::new('Parameters contain unsupported fields.')
    }
}

function Get-McopRequiredText {
    param(
        [Parameter(Mandatory)]
        [hashtable] $Parameters,
        [Parameter(Mandatory)]
        [string] $Name,
        [int] $MinimumLength = 1,
        [int] $MaximumLength = 500
    )

    if (-not $Parameters.ContainsKey($Name)) {
        throw [System.ArgumentException]::new("Required parameter '$Name' is missing.")
    }
    $value = [string]$Parameters[$Name]
    if ($value.Trim().Length -lt $MinimumLength -or $value.Length -gt $MaximumLength) {
        throw [System.ArgumentException]::new("Parameter '$Name' is invalid.")
    }
    $value.Trim()
}

function ConvertTo-McopByteCount {
    param([AllowNull()] [object] $Value)

    if ($null -eq $Value) {
        return 0L
    }
    try {
        return [long]$Value.Value.ToBytes()
    }
    catch {
        # Continue with the normalized textual form.
    }
    $text = [string]$Value
    if ($text -match '\(([0-9,\.]+) bytes\)') {
        return [long](($matches[1] -replace '[^0-9]', ''))
    }
    0L
}

function Get-McopProviderVersion {
    param(
        [Parameter(Mandatory)]
        [object] $Mailbox,
        [Parameter(Mandatory)]
        [object[]] $Delegations
    )

    $versionInput = [ordered]@{
        externalId = [string]$Mailbox.ExternalDirectoryObjectId
        type = [string]$Mailbox.RecipientTypeDetails
        primary = [string]$Mailbox.PrimarySmtpAddress
        addresses = @($Mailbox.EmailAddresses | ForEach-Object { [string]$_ } | Sort-Object)
        forwardingAddress = [string]$Mailbox.ForwardingAddress
        forwardingSmtpAddress = [string]$Mailbox.ForwardingSmtpAddress
        deliver = [bool]$Mailbox.DeliverToMailboxAndForward
        delegations = @($Delegations | Sort-Object permissionType, trusteeExternalId)
    } | ConvertTo-Json -Depth 10 -Compress
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($versionInput))
    [Convert]::ToInt64(([Convert]::ToHexString($hash).Substring(0, 14)), 16)
}

function Resolve-McopTrustee {
    param([Parameter(Mandatory)] [string] $Identity)

    # Dezelfde beheerders en groepen komen over een mailboxpagina tientallen keren
    # terug. De cache leeft uitsluitend binnen één bridge-invocatie, dus er is
    # geen sessieoverschrijdende staat en de freshness verandert niet.
    if ($null -ne $script:TrusteeCache -and $script:TrusteeCache.ContainsKey($Identity)) {
        return $script:TrusteeCache[$Identity]
    }

    $recipient = Get-Recipient -Identity $Identity -ErrorAction Stop
    $type = if ([string]$recipient.RecipientTypeDetails -match 'Group') {
        'identity.group'
    }
    else {
        'identity.user'
    }
    $trustee = [pscustomobject]@{
        externalId = [string]$recipient.ExternalDirectoryObjectId
        objectType = $type
        projectionType = if ($type -eq 'identity.group') { 'group' } else { 'direct' }
    }
    if ($null -ne $script:TrusteeCache) {
        $script:TrusteeCache[$Identity] = $trustee
    }
    $trustee
}

function Get-McopMailboxDelegations {
    param([Parameter(Mandatory)] [object] $Mailbox)

    $items = [Collections.Generic.List[object]]::new()
    foreach ($permission in @(Get-EXOMailboxPermission -Identity $Mailbox.ExternalDirectoryObjectId -ErrorAction Stop)) {
        if ($permission.IsInherited -or $permission.Deny -or [string]$permission.User -eq 'NT AUTHORITY\SELF') {
            continue
        }
        if (@($permission.AccessRights) -notcontains 'FullAccess') {
            continue
        }
        $trustee = Resolve-McopTrustee -Identity ([string]$permission.User)
        $items.Add([pscustomobject]@{
            permissionType = 'FullAccess'
            trusteeExternalId = $trustee.externalId
            trusteeObjectType = $trustee.objectType
            projectionType = $trustee.projectionType
            autoMapping = $null
        })
    }
    foreach ($permission in @(Get-RecipientPermission -Identity $Mailbox.ExternalDirectoryObjectId -ErrorAction Stop)) {
        if (@($permission.AccessRights) -notcontains 'SendAs' -or [string]$permission.Trustee -eq 'NT AUTHORITY\SELF') {
            continue
        }
        $trustee = Resolve-McopTrustee -Identity ([string]$permission.Trustee)
        $items.Add([pscustomobject]@{
            permissionType = 'SendAs'
            trusteeExternalId = $trustee.externalId
            trusteeObjectType = $trustee.objectType
            projectionType = $trustee.projectionType
            autoMapping = $null
        })
    }
    foreach ($identity in @($Mailbox.GrantSendOnBehalfTo)) {
        $trustee = Resolve-McopTrustee -Identity ([string]$identity)
        $items.Add([pscustomobject]@{
            permissionType = 'SendOnBehalf'
            trusteeExternalId = $trustee.externalId
            trusteeObjectType = $trustee.objectType
            projectionType = $trustee.projectionType
            autoMapping = $null
        })
    }
    @($items)
}

function ConvertTo-McopMailboxObject {
    param([Parameter(Mandatory)] [object] $Mailbox)

    $externalId = [string]$Mailbox.ExternalDirectoryObjectId
    if ([string]::IsNullOrWhiteSpace($externalId)) {
        $externalId = [string]$Mailbox.ExchangeGuid
    }
    if ([string]::IsNullOrWhiteSpace($externalId)) {
        throw [System.InvalidOperationException]::new('Mailbox has no stable external identifier.')
    }
    $statistics = Get-EXOMailboxStatistics -Identity $externalId -ErrorAction Stop
    $archiveBytes = 0L
    if ([string]$Mailbox.ArchiveStatus -eq 'Active') {
        try {
            $archive = Get-EXOMailboxStatistics -Identity $externalId -Archive -ErrorAction Stop
            $archiveBytes = ConvertTo-McopByteCount -Value $archive.TotalItemSize
        }
        catch {
            $archiveBytes = 0L
        }
    }
    $automaticReply = Get-MailboxAutoReplyConfiguration -Identity $externalId -ErrorAction Stop
    $delegations = @(Get-McopMailboxDelegations -Mailbox $Mailbox)
    $addresses = @($Mailbox.EmailAddresses | ForEach-Object {
        $text = [string]$_
        if ($text -match '^(?i)smtp:(.+)$') { $matches[1].ToLowerInvariant() }
    } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Sort-Object -Unique)
    $forwardingSmtp = [string]$Mailbox.ForwardingSmtpAddress
    if ($forwardingSmtp.StartsWith('smtp:', [StringComparison]::OrdinalIgnoreCase)) {
        $forwardingSmtp = $forwardingSmtp.Substring(5)
    }
    $externalForwarding = -not [string]::IsNullOrWhiteSpace($forwardingSmtp) -and
        -not $forwardingSmtp.EndsWith('@' + ([string]$Mailbox.PrimarySmtpAddress).Split('@')[-1], [StringComparison]::OrdinalIgnoreCase)
    $relationships = @($delegations | ForEach-Object {
        [ordered]@{
            sourceExternalId = $externalId
            sourceObjectType = 'exchange.mailbox'
            targetExternalId = $_.trusteeExternalId
            targetObjectType = $_.trusteeObjectType
            relationshipType = 'MAILBOX_' + $_.permissionType.ToUpperInvariant()
            projectionType = $_.projectionType
            coverage = 'complete'
            coverageReason = $null
            properties = @{ autoMapping = $_.autoMapping }
        }
    })
    $properties = [ordered]@{
        mailboxType = [string]$Mailbox.RecipientTypeDetails
        primarySmtpAddress = ([string]$Mailbox.PrimarySmtpAddress).ToLowerInvariant()
        aliases = $addresses
        acceptedDomains = @()
        prohibitSendQuotaBytes = ConvertTo-McopByteCount -Value $Mailbox.ProhibitSendQuota
        totalItemSizeBytes = ConvertTo-McopByteCount -Value $statistics.TotalItemSize
        archiveStatus = [string]$Mailbox.ArchiveStatus
        archiveTotalItemSizeBytes = $archiveBytes
        litigationHoldEnabled = [bool]$Mailbox.LitigationHoldEnabled
        inPlaceHoldsCount = @($Mailbox.InPlaceHolds).Count
        retentionHoldEnabled = [bool]$Mailbox.RetentionHoldEnabled
        forwardingAddress = if ($null -eq $Mailbox.ForwardingAddress) { $null } else { [string]$Mailbox.ForwardingAddress }
        forwardingSmtpAddress = if ([string]::IsNullOrWhiteSpace($forwardingSmtp)) { $null } else { $forwardingSmtp }
        deliverToMailboxAndForward = [bool]$Mailbox.DeliverToMailboxAndForward
        externalForwarding = $externalForwarding
        automaticReplyState = [string]$automaticReply.AutoReplyState
        automaticReplyAudience = [string]$automaticReply.ExternalAudience
        hasInternalReplyMessage = -not [string]::IsNullOrWhiteSpace([string]$automaticReply.InternalMessage)
        hasExternalReplyMessage = -not [string]::IsNullOrWhiteSpace([string]$automaticReply.ExternalMessage)
        contentRetrieved = $false
    }
    [ordered]@{
        externalId = $externalId
        objectType = 'exchange.mailbox'
        displayName = [string]$Mailbox.DisplayName
        canonicalName = ([string]$Mailbox.PrimarySmtpAddress).ToLowerInvariant()
        status = 'active'
        sourceOfAuthority = 'exchangeOnline'
        risk = if ($externalForwarding) { 'medium' } else { 'low' }
        health = if ($externalForwarding) { 'attention' } else { 'healthy' }
        accountEnabled = $true
        isPrivileged = $false
        properties = $properties
        providerVersion = Get-McopProviderVersion -Mailbox $Mailbox -Delegations $delegations
        removed = $false
        collectionMethod = 'exchange-online-powershell'
        coverage = @{
            mailbox = 'complete'
            statistics = 'complete'
            archive = 'complete'
            forwarding = 'complete'
            automaticReply = 'complete'
            delegations = 'complete'
        }
        relationships = $relationships
    }
}

function Get-McopMailbox {
    param([Parameter(Mandatory)] [string] $ExternalId)

    if ($ExternalId.Length -gt 256) {
        throw [System.ArgumentException]::new('Mailbox externalId is invalid.')
    }
    $mailbox = Get-EXOMailbox -ExternalDirectoryObjectId $ExternalId -PropertySets Quota,Archive,Hold,Delivery,Retention -Properties @(
        'DisplayName', 'PrimarySmtpAddress', 'EmailAddresses', 'RecipientTypeDetails',
        'ExchangeGuid', 'ExternalDirectoryObjectId', 'ForwardingAddress',
        'ForwardingSmtpAddress', 'DeliverToMailboxAndForward', 'GrantSendOnBehalfTo'
    ) -ErrorAction Stop
    if ($null -eq $mailbox) {
        throw [System.InvalidOperationException]::new('Mailbox was not found.')
    }
    $mailbox
}

function New-McopCollaborationObject {
    param(
        [Parameter(Mandatory)] [string] $ExternalId,
        [Parameter(Mandatory)] [string] $ObjectType,
        [Parameter(Mandatory)] [string] $DisplayName,
        [AllowNull()] [string] $Risk,
        [Parameter(Mandatory)] [hashtable] $Properties,
        [string] $Health = 'healthy',
        [string] $Coverage = 'complete'
    )

    [ordered]@{
        externalId = $ExternalId
        objectType = $ObjectType
        displayName = $DisplayName
        canonicalName = $null
        status = 'active'
        sourceOfAuthority = 'exchangeOnline'
        risk = $Risk
        health = $Health
        accountEnabled = $true
        isPrivileged = $false
        properties = $Properties
        providerVersion = 1
        removed = $false
        collectionMethod = 'exchange-online-powershell'
        coverage = @{
            metadata = $Coverage
            messageContent = 'notCollected'
            privateKeyMaterial = 'notCollected'
        }
        relationships = @()
    }
}

function Get-McopRuleComponentNames {
    param([AllowNull()] [object[]] $Components)

    @($Components | ForEach-Object {
        if ($null -eq $_) {
            return
        }
        $name = [string]$_.Name
        if ([string]::IsNullOrWhiteSpace($name)) {
            $name = $_.GetType().Name
        }
        if ($name.Length -le 128) {
            $name
        }
    } | Sort-Object -Unique)
}

function Get-McopExchangeCollaborationItems {
    param([Parameter(Mandatory)] [string] $Scope)

    if ($Scope -notin @('exchange-mailflow', 'exchange-domain-health')) {
        throw [System.ArgumentException]::new('Collaboration inventory scope is invalid.')
    }
    $items = [Collections.Generic.List[object]]::new()
    $domains = @(Get-AcceptedDomain -ErrorAction Stop | Sort-Object DomainName)
    if ($Scope -eq 'exchange-mailflow') {
        foreach ($domain in $domains) {
            $domainName = ([string]$domain.DomainName).ToLowerInvariant()
            $items.Add((New-McopCollaborationObject `
                -ExternalId $domainName `
                -ObjectType 'exchange.acceptedDomain' `
                -DisplayName $domainName `
                -Risk $(if ([string]$domain.DomainType -eq 'Authoritative') { 'low' } else { 'medium' }) `
                -Properties @{
                    domainName = $domainName
                    domainType = [string]$domain.DomainType
                    default = [bool]$domain.Default
                    verified = [bool]$domain.IsVerified
                    matchSubDomains = [bool]$domain.MatchSubDomains
                }))
        }
        foreach ($rule in @(Get-TransportRule -ErrorAction Stop | Sort-Object Priority, Identity)) {
            $id = [string]$rule.Identity
            if ([string]::IsNullOrWhiteSpace($id)) { $id = [string]$rule.Name }
            $items.Add((New-McopCollaborationObject `
                -ExternalId $id `
                -ObjectType 'exchange.transportRule' `
                -DisplayName ([string]$rule.Name) `
                -Risk $(if ([string]$rule.Mode -eq 'Enforce' -and [string]$rule.State -eq 'Enabled') { 'low' } else { 'medium' }) `
                -Properties @{
                    state = [string]$rule.State
                    mode = [string]$rule.Mode
                    priority = [int]$rule.Priority
                    predicateNames = @(Get-McopRuleComponentNames -Components @($rule.Conditions))
                    exceptionNames = @(Get-McopRuleComponentNames -Components @($rule.Exceptions))
                    actionNames = @(Get-McopRuleComponentNames -Components @($rule.Actions))
                    configurationSummaryOnly = $true
                    contentRetrieved = $false
                }))
        }
        foreach ($connector in @(Get-InboundConnector -ErrorAction Stop | Sort-Object Identity)) {
            $id = [string]$connector.Identity
            if ([string]::IsNullOrWhiteSpace($id)) { $id = [string]$connector.Name }
            $items.Add((New-McopCollaborationObject `
                -ExternalId $id `
                -ObjectType 'exchange.inboundConnector' `
                -DisplayName ([string]$connector.Name) `
                -Risk $(if ([bool]$connector.RequireTls) { 'low' } else { 'medium' }) `
                -Properties @{
                    enabled = [bool]$connector.Enabled
                    connectorType = [string]$connector.ConnectorType
                    senderDomains = @($connector.SenderDomains | ForEach-Object { [string]$_ })
                    requireTls = [bool]$connector.RequireTls
                    restrictDomainsToCertificate = [bool]$connector.RestrictDomainsToCertificate
                    restrictDomainsToIpAddresses = [bool]$connector.RestrictDomainsToIPAddresses
                    cloudServicesMailEnabled = [bool]$connector.CloudServicesMailEnabled
                }))
        }
        foreach ($connector in @(Get-OutboundConnector -ErrorAction Stop | Sort-Object Identity)) {
            $id = [string]$connector.Identity
            if ([string]::IsNullOrWhiteSpace($id)) { $id = [string]$connector.Name }
            $items.Add((New-McopCollaborationObject `
                -ExternalId $id `
                -ObjectType 'exchange.outboundConnector' `
                -DisplayName ([string]$connector.Name) `
                -Risk $(if ([string]$connector.TlsSettings -eq 'DomainValidation') { 'low' } else { 'medium' }) `
                -Properties @{
                    enabled = [bool]$connector.Enabled
                    connectorType = [string]$connector.ConnectorType
                    recipientDomains = @($connector.RecipientDomains | ForEach-Object { [string]$_ })
                    tlsSettings = [string]$connector.TlsSettings
                    smartHosts = @($connector.SmartHosts | ForEach-Object { [string]$_ })
                    routeAllMessagesViaOnPremises = [bool]$connector.RouteAllMessagesViaOnPremises
                    cloudServicesMailEnabled = [bool]$connector.CloudServicesMailEnabled
                }))
        }
        return @($items)
    }

    $dkimByDomain = @{}
    foreach ($dkim in @(Get-DkimSigningConfig -ErrorAction Stop | Sort-Object Domain)) {
        $domainName = ([string]$dkim.Domain).ToLowerInvariant()
        if ([string]::IsNullOrWhiteSpace($domainName)) { continue }
        $dkimByDomain[$domainName] = $dkim
        $items.Add((New-McopCollaborationObject `
            -ExternalId ($domainName + ':dkim') `
            -ObjectType 'exchange.dkimConfig' `
            -DisplayName ($domainName + ' — DKIM') `
            -Risk $(if ([bool]$dkim.Enabled) { 'low' } else { 'high' }) `
            -Health $(if ([bool]$dkim.Enabled) { 'healthy' } else { 'attention' }) `
            -Properties @{
                domainName = $domainName
                enabled = [bool]$dkim.Enabled
                status = [string]$dkim.Status
                selector1Cname = [string]$dkim.Selector1CNAME
                selector2Cname = [string]$dkim.Selector2CNAME
                keyMaterialCollected = $false
            }))
    }
    foreach ($domain in $domains) {
        $domainName = ([string]$domain.DomainName).ToLowerInvariant()
        $dkim = $dkimByDomain[$domainName]
        $dkimState = if ($null -eq $dkim) { 'unknown' } elseif ([bool]$dkim.Enabled) { 'enabled' } else { 'disabled' }
        $items.Add((New-McopCollaborationObject `
            -ExternalId ($domainName + ':email-auth') `
            -ObjectType 'exchange.emailAuthentication' `
            -DisplayName ($domainName + ' — email authentication') `
            -Risk $null `
            -Health 'unknown' `
            -Coverage 'configurationOnly' `
            -Properties @{
                domainName = $domainName
                dkim = $dkimState
                spf = 'unknown'
                dmarc = 'unknown'
                dmarcPolicy = $null
                observationCoverage = 'configurationOnly'
            }))
        $items.Add((New-McopCollaborationObject `
            -ExternalId ($domainName + ':dns') `
            -ObjectType 'collaboration.dnsHealth' `
            -DisplayName ($domainName + ' — DNS health') `
            -Risk $null `
            -Health 'unknown' `
            -Coverage 'configurationOnly' `
            -Properties @{
                domainName = $domainName
                coverage = 'configurationOnly'
                mx = @{ expected = $null; observed = $null; state = 'unknown' }
                spf = @{ recommended = 'v=spf1 include:spf.protection.outlook.com -all'; observed = $null; state = 'unknown' }
                dmarc = @{ recommended = 'v=DMARC1; p=reject'; observed = $null; state = 'unknown' }
                autodiscover = @{ expected = 'autodiscover.outlook.com'; observed = $null; state = 'unknown' }
                selector1Cname = if ($null -eq $dkim) { $null } else { [string]$dkim.Selector1CNAME }
                selector2Cname = if ($null -eq $dkim) { $null } else { [string]$dkim.Selector2CNAME }
            }))
        $items.Add((New-McopCollaborationObject `
            -ExternalId ($domainName + ':certificate') `
            -ObjectType 'collaboration.certificateHealth' `
            -DisplayName ('autodiscover.' + $domainName + ' — TLS certificate') `
            -Risk $null `
            -Health 'unknown' `
            -Coverage 'notObserved' `
            -Properties @{
                domainName = $domainName
                endpoint = 'autodiscover.' + $domainName + ':443'
                observationCoverage = 'notObserved'
                subject = $null
                issuer = $null
                notBefore = $null
                notAfter = $null
                daysRemaining = $null
                privateKeyCollected = $false
            }))
    }
    @($items)
}

function Invoke-McopMailboxAction {
    param([Parameter(Mandatory)] [hashtable] $Parameters)

    $actionCode = Get-McopRequiredText -Parameters $Parameters -Name 'actionCode' -MinimumLength 11 -MaximumLength 11
    if ($actionCode -notin $script:ActionCodes) {
        throw [System.InvalidOperationException]::new('Mailbox action is not allowlisted.')
    }
    $externalId = Get-McopRequiredText -Parameters $Parameters -Name 'targetExternalId' -MaximumLength 256
    $reason = Get-McopRequiredText -Parameters $Parameters -Name 'reason' -MinimumLength 5 -MaximumLength 500
    $null = $reason
    $mailbox = Get-McopMailbox -ExternalId $externalId
    $current = ConvertTo-McopMailboxObject -Mailbox $mailbox
    if ([long]$Parameters.expectedProviderVersion -ne [long]$current.providerVersion) {
        throw [System.InvalidOperationException]::new('Mailbox changed after preview.')
    }
    $changed = $true
    switch ($actionCode) {
        'ACT-MBX-001' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            $exists = @($current.relationships | Where-Object {
                $_.relationshipType -eq 'MAILBOX_FULLACCESS' -and $_.targetExternalId -eq $trustee
            }).Count -gt 0
            if ($exists) { $changed = $false } else {
                Add-MailboxPermission -Identity $externalId -User $trustee -AccessRights FullAccess -InheritanceType All -AutoMapping:([bool]$Parameters.autoMapping) -Confirm:$false -ErrorAction Stop
            }
        }
        'ACT-MBX-002' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            $exists = @($current.relationships | Where-Object {
                $_.relationshipType -eq 'MAILBOX_FULLACCESS' -and $_.targetExternalId -eq $trustee
            }).Count -gt 0
            if (-not $exists) { $changed = $false } else {
                Remove-MailboxPermission -Identity $externalId -User $trustee -AccessRights FullAccess -InheritanceType All -Confirm:$false -ErrorAction Stop
            }
        }
        'ACT-MBX-003' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            Add-RecipientPermission -Identity $externalId -Trustee $trustee -AccessRights SendAs -Confirm:$false -ErrorAction Stop
        }
        'ACT-MBX-004' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            Remove-RecipientPermission -Identity $externalId -Trustee $trustee -AccessRights SendAs -Confirm:$false -ErrorAction Stop
        }
        'ACT-MBX-005' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            Set-Mailbox -Identity $externalId -GrantSendOnBehalfTo @{ Add = $trustee } -ErrorAction Stop
        }
        'ACT-MBX-006' {
            $trustee = Get-McopRequiredText -Parameters $Parameters -Name 'trusteeExternalId' -MaximumLength 256
            Set-Mailbox -Identity $externalId -GrantSendOnBehalfTo @{ Remove = $trustee } -ErrorAction Stop
        }
        'ACT-MBX-007' {
            $address = Get-McopRequiredText -Parameters $Parameters -Name 'smtpAddress' -MaximumLength 320
            if (@($current.properties.aliases) -contains $address.ToLowerInvariant()) { $changed = $false } else {
                Set-Mailbox -Identity $externalId -EmailAddresses @{ Add = "smtp:$address" } -ErrorAction Stop
            }
        }
        'ACT-MBX-008' {
            $address = Get-McopRequiredText -Parameters $Parameters -Name 'smtpAddress' -MaximumLength 320
            if ($address -eq $current.properties.primarySmtpAddress) {
                throw [System.InvalidOperationException]::new('Primary SMTP removal is blocked.')
            }
            if (@($current.properties.aliases) -notcontains $address.ToLowerInvariant()) { $changed = $false } else {
                Set-Mailbox -Identity $externalId -EmailAddresses @{ Remove = "smtp:$address" } -ErrorAction Stop
            }
        }
        'ACT-MBX-009' {
            if (-not $current.properties.externalForwarding -and
                $null -eq $current.properties.forwardingAddress -and
                $null -eq $current.properties.forwardingSmtpAddress) {
                $changed = $false
            }
            else {
                Set-Mailbox -Identity $externalId -ForwardingAddress $null -ForwardingSmtpAddress $null -DeliverToMailboxAndForward:$false -ErrorAction Stop
            }
        }
        'ACT-MBX-010' {
            if (-not [bool]$Parameters.offboardingAuthorized) {
                throw [System.UnauthorizedAccessException]::new('Offboarding authorization is required.')
            }
            if ([long]$current.properties.totalItemSizeBytes -gt 53687091200 -or
                [bool]$current.properties.litigationHoldEnabled -or
                [int]$current.properties.inPlaceHoldsCount -gt 0 -or
                [bool]$current.properties.retentionHoldEnabled) {
                throw [System.InvalidOperationException]::new('Mailbox conversion guardrails blocked the operation.')
            }
            if ($current.properties.mailboxType -eq 'SharedMailbox') { $changed = $false } else {
                Set-Mailbox -Identity $externalId -Type Shared -ErrorAction Stop
            }
        }
    }
    $validated = $null
    for ($attempt = 0; $attempt -lt 6; $attempt++) {
        $validated = ConvertTo-McopMailboxObject -Mailbox (Get-McopMailbox -ExternalId $externalId)
        if (-not $changed -or [long]$validated.providerVersion -ne [long]$current.providerVersion) {
            break
        }
        Start-Sleep -Seconds 2
    }
    [ordered]@{
        status = if ($changed) { 'succeeded' } else { 'noOp' }
        items = @($validated)
        relationships = @($validated.relationships)
        nextContinuation = $null
        diagnostics = @('Typed Exchange mailbox action completed without content access.')
        providerRequestIds = @()
        error = $null
    }
}

function Test-McopExchangeRequest {
    param(
        [Parameter(Mandatory)] [string] $OperationCode,
        [Parameter(Mandatory)] [string] $TenantId,
        [Parameter(Mandatory)] [string] $AccessToken,
        [Parameter(Mandatory)] [hashtable] $Parameters
    )

    if ($OperationCode -notin @($script:Operations.code)) {
        throw [System.InvalidOperationException]::new('Operation code is not allowlisted.')
    }
    if ($TenantId.Length -gt 256 -or $AccessToken.Length -lt 32) {
        throw [System.ArgumentException]::new('Provider session input is invalid.')
    }
    Test-McopExchangeParameters -OperationCode $OperationCode -Parameters $Parameters
}

function Get-McopExchangeSessionFingerprint {
    param(
        [Parameter(Mandatory)] [string] $TenantId,
        [Parameter(Mandatory)] [string] $UserPrincipalName,
        [Parameter(Mandatory)] [string] $AccessToken
    )

    # Het token zit in de vingerafdruk, niet alleen de identiteit. Daardoor kan
    # een hergebruikte sessie nooit langer leven dan het token waarmee de
    # aanroeper zojuist is geautoriseerd: zodra dat token wijzigt, wijzigt de
    # vingerafdruk en wordt de sessie verworpen.
    $material = "$TenantId`n$UserPrincipalName`n$AccessToken"
    [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($material))
    ).ToLowerInvariant()
}

function Connect-McopExchangeSession {
    <#
        .SYNOPSIS
        Opent een herbruikbare Exchange-sessie voor precies een tenant, account en token.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $TenantId,
        [Parameter(Mandatory)] [ValidatePattern('^[^@\s]+@[^@\s]+$')] [string] $UserPrincipalName,
        [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $AccessToken
    )

    if ($TenantId.Length -gt 256 -or $AccessToken.Length -lt 32) {
        throw [System.ArgumentException]::new('Provider session input is invalid.')
    }
    Disconnect-McopExchangeSession
    Import-Module ExchangeOnlineManagement -RequiredVersion 3.11.1 -ErrorAction Stop
    $null = Connect-ExchangeOnline -AccessToken $AccessToken -UserPrincipalName $UserPrincipalName -ShowBanner:$false -ShowProgress:$false -CommandName $script:ImportedCommands -ErrorAction Stop
    $script:SessionFingerprint = Get-McopExchangeSessionFingerprint `
        -TenantId $TenantId `
        -UserPrincipalName $UserPrincipalName `
        -AccessToken $AccessToken
    $script:SessionUserPrincipalName = $UserPrincipalName
}

function Disconnect-McopExchangeSession {
    [CmdletBinding()]
    param()

    $script:SessionFingerprint = $null
    $script:SessionUserPrincipalName = $null
    try {
        Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue
    }
    catch {
        # Een reeds gesloten sessie is geen fout.
    }
}

function Invoke-McopExchangeSessionOperation {
    <#
        .SYNOPSIS
        Voert een operation uit op een bestaande sessie, maar uitsluitend wanneer
        tenant, account en token exact overeenkomen met waarmee die sessie is
        geopend. Elke afwijking is fail-closed.
    #>
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $OperationCode,
        [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $TenantId,
        [Parameter(Mandatory)] [ValidatePattern('^[^@\s]+@[^@\s]+$')] [string] $UserPrincipalName,
        [Parameter(Mandatory)] [ValidateNotNullOrEmpty()] [string] $AccessToken,
        [Parameter(Mandatory)] [ValidateNotNull()] [hashtable] $Parameters
    )

    Test-McopExchangeRequest `
        -OperationCode $OperationCode `
        -TenantId $TenantId `
        -AccessToken $AccessToken `
        -Parameters $Parameters
    if ($OperationCode -eq 'ExchangeOnline.Mailbox.Action.V1') {
        throw [System.InvalidOperationException]::new(
            'Muterende Exchangeoperations gebruiken nooit een hergebruikte sessie.')
    }
    if ([string]::IsNullOrEmpty($script:SessionFingerprint)) {
        throw [System.InvalidOperationException]::new('There is no active Exchange session.')
    }
    $expected = Get-McopExchangeSessionFingerprint `
        -TenantId $TenantId `
        -UserPrincipalName $UserPrincipalName `
        -AccessToken $AccessToken
    if (-not [System.Security.Cryptography.CryptographicOperations]::FixedTimeEquals(
            [Text.Encoding]::UTF8.GetBytes($script:SessionFingerprint),
            [Text.Encoding]::UTF8.GetBytes($expected))) {
        Disconnect-McopExchangeSession
        throw [System.InvalidOperationException]::new(
            'De actieve Exchange-sessie hoort niet bij deze tenant, dit account en dit token.')
    }

    $script:TrusteeCache = @{}
    try {
        Invoke-McopExchangeTypedOperation `
            -OperationCode $OperationCode `
            -UserPrincipalName $UserPrincipalName `
            -Parameters $Parameters
    }
    finally {
        $script:TrusteeCache = $null
    }
}

function Invoke-McopExchangeTypedOperation {
    <#
        .SYNOPSIS
        Voert een gevalideerde, allowlisted operation uit op een reeds
        verbonden Exchange-sessie. Connect en Disconnect horen bij de
        aanroeper, zodat er precies een plek is die de sessielevensduur
        bepaalt.
    #>
    param(
        [Parameter(Mandatory)] [string] $OperationCode,
        [Parameter(Mandatory)] [string] $UserPrincipalName,
        [Parameter(Mandatory)] [hashtable] $Parameters
    )

    if ($OperationCode -eq 'ExchangeOnline.Diagnostics.V1') {
        $diagnostics = [Collections.Generic.List[string]]::new()
        foreach ($command in $script:ImportedCommands) {
            if ($null -ne (Get-Command $command -ErrorAction SilentlyContinue)) {
                $diagnostics.Add("cmdlet:$command")
            }
        }
        try {
            foreach ($assignment in @(Get-ManagementRoleAssignment -RoleAssignee $UserPrincipalName -GetEffectiveUsers -ErrorAction Stop)) {
                $diagnostics.Add('role:' + [string]$assignment.Role)
            }
        }
        catch {
            $diagnostics.Add('RBAC-role-introspection unavailable; cmdlet availability remains authoritative for this session.')
        }
        return [ordered]@{
            status = 'connected'
            items = @()
            relationships = @()
            nextContinuation = $null
            diagnostics = @($diagnostics)
            providerRequestIds = @()
            error = $null
        }
    }
    if ($OperationCode -eq 'ExchangeOnline.Mailbox.Inventory.V1') {
        $pageSize = [int]$Parameters.pageSize
        if ($pageSize -lt 1 -or $pageSize -gt $script:MaximumInventoryPageSize) {
            throw [System.ArgumentOutOfRangeException]::new('pageSize')
        }
        $offset = 0
        if (-not [string]::IsNullOrWhiteSpace([string]$Parameters.continuation)) {
            if ([string]$Parameters.continuation -notmatch '^exchange:([0-9]{1,5})$') {
                throw [System.ArgumentException]::new('Continuation is invalid.')
            }
            $offset = [int]$matches[1]
        }
        if ($offset -gt $script:MaximumInventoryOffset) {
            throw [System.ArgumentOutOfRangeException]::new('continuation')
        }
        # De begrensde set wordt per pagina identiek opgehaald en gesorteerd.
        # Een prefix van (offset + pageSize + 1) sorteren levert per pagina een
        # andere volgorde op, waardoor mailboxen tussen pagina's konden
        # verdwijnen of dubbel verschijnen.
        $mailboxes = @(Get-EXOMailbox -ResultSize ($script:MaximumInventoryOffset + 1) -PropertySets Quota,Archive,Hold,Delivery,Retention -Properties @(
            'DisplayName', 'PrimarySmtpAddress', 'EmailAddresses', 'RecipientTypeDetails',
            'ExchangeGuid', 'ExternalDirectoryObjectId', 'ForwardingAddress',
            'ForwardingSmtpAddress', 'DeliverToMailboxAndForward', 'GrantSendOnBehalfTo'
        ) -ErrorAction Stop | Sort-Object ExternalDirectoryObjectId)
        $selected = @($mailboxes | Select-Object -Skip $offset -First $pageSize)
        $items = @($selected | ForEach-Object { ConvertTo-McopMailboxObject -Mailbox $_ })
        $hasMore = $mailboxes.Count -gt ($offset + $pageSize)
        return [ordered]@{
            status = 'succeeded'
            items = $items
            relationships = @($items | ForEach-Object { $_.relationships })
            nextContinuation = if ($hasMore) { 'exchange:' + ($offset + $pageSize) } else { $null }
            diagnostics = @('Bounded Exchange mailbox page collected; mailbox content was not requested.')
            providerRequestIds = @()
            error = $null
        }
    }
    if ($OperationCode -eq 'ExchangeOnline.Collaboration.Inventory.V1') {
        $scope = Get-McopRequiredText -Parameters $Parameters -Name 'scope' -MaximumLength 64
        $pageSize = [int]$Parameters.pageSize
        if ($pageSize -lt 1 -or $pageSize -gt $script:MaximumInventoryPageSize) {
            throw [System.ArgumentOutOfRangeException]::new('pageSize')
        }
        $offset = 0
        if (-not [string]::IsNullOrWhiteSpace([string]$Parameters.continuation)) {
            if ([string]$Parameters.continuation -notmatch '^exchange-collaboration:([0-9]{1,5})$') {
                throw [System.ArgumentException]::new('Continuation is invalid.')
            }
            $offset = [int]$matches[1]
        }
        if ($offset -gt $script:MaximumInventoryOffset) {
            throw [System.ArgumentOutOfRangeException]::new('continuation')
        }
        $all = @(Get-McopExchangeCollaborationItems -Scope $scope)
        $selected = @($all | Select-Object -Skip $offset -First $pageSize)
        $hasMore = $all.Count -gt ($offset + $pageSize)
        return [ordered]@{
            status = 'succeeded'
            items = $selected
            relationships = @()
            nextContinuation = if ($hasMore) { 'exchange-collaboration:' + ($offset + $pageSize) } else { $null }
            diagnostics = @('Bounded Exchange Collaboration metadata collected without message content or private key material.')
            providerRequestIds = @()
            error = $null
        }
    }
    if ($OperationCode -eq 'ExchangeOnline.Mailbox.Refresh.V1') {
        $externalId = Get-McopRequiredText -Parameters $Parameters -Name 'externalId' -MaximumLength 256
        $item = ConvertTo-McopMailboxObject -Mailbox (Get-McopMailbox -ExternalId $externalId)
        return [ordered]@{
            status = 'succeeded'
            items = @($item)
            relationships = @($item.relationships)
            nextContinuation = $null
            diagnostics = @('Mailbox live-refreshed without content access.')
            providerRequestIds = @()
            error = $null
        }
    }
    Invoke-McopMailboxAction -Parameters $Parameters
}

function Invoke-McopExchangeOperation {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string] $OperationCode,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string] $TenantId,

        [Parameter(Mandatory)]
        [ValidatePattern('^[^@\s]+@[^@\s]+$')]
        [string] $UserPrincipalName,

        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string] $AccessToken,

        [Parameter(Mandatory)]
        [ValidateNotNull()]
        [hashtable] $Parameters
    )

    Test-McopExchangeRequest `
        -OperationCode $OperationCode `
        -TenantId $TenantId `
        -AccessToken $AccessToken `
        -Parameters $Parameters
    Import-Module ExchangeOnlineManagement -RequiredVersion 3.11.1 -ErrorAction Stop
    $script:TrusteeCache = @{}
    try {
        $null = Connect-ExchangeOnline -AccessToken $AccessToken -UserPrincipalName $UserPrincipalName -ShowBanner:$false -ShowProgress:$false -CommandName $script:ImportedCommands -ErrorAction Stop
        Invoke-McopExchangeTypedOperation -OperationCode $OperationCode -UserPrincipalName $UserPrincipalName -Parameters $Parameters
    }
    finally {
        try {
            Disconnect-ExchangeOnline -Confirm:$false -ErrorAction SilentlyContinue
        }
        finally {
            $AccessToken = $null
            $script:TrusteeCache = $null
        }
    }
}

Export-ModuleMember -Function @(
    'Get-McopExchangeOperationCatalog',
    'Invoke-McopExchangeOperation',
    'Connect-McopExchangeSession',
    'Disconnect-McopExchangeSession',
    'Invoke-McopExchangeSessionOperation'
)
