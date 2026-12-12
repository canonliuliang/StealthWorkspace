#requires -Version 7.2
# Anonymous, GET-only checks. No API key, login session, email request or D1 access.
param(
    [ValidateSet('Inspect','ProtectedTest','ProtectedPublic')]
    [string]$Expect = 'Inspect'
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$names = @('id.stealthworkspace.win','sync.stealthworkspace.win','stealth-cloud-sync.canonliuliang-cloud.workers.dev')
$get = @{ Method='Get'; MaximumRedirection=0; TimeoutSec=15 }
$checks = foreach ($name in $names) {
    $origin = 'https://' + $name
    $health = Invoke-RestMethod @get -Uri "$origin/health" -Headers @{ Accept='application/json' }
    $headers = @{ 'X-Stealth-Web'='1'; 'Sec-Fetch-Site'='same-origin'; Origin=$origin }
    $guest = Invoke-RestMethod @get -Uri "$origin/account/api/overview" -Headers $headers
    $page = Invoke-WebRequest @get -Uri "$origin/" -Headers @{ Accept='text/html' }
    if (!$health.ok -or $health.service -cne 'stealth-cloud-sync' -or $health.version -ne 5 -or
        $health.accountProtocol -ne 2 -or $health.partBytes -ne 8388608 -or $health.storage -cne 'r2' -or
        $guest.signedIn -isnot [bool] -or $guest.signedIn -or $guest.service.storage -cne 'R2' -or
        $guest.service.email -isnot [bool] -or $guest.service.test -isnot [bool] -or
        $health.emailLogin -ne $guest.service.email -or
        ($null -ne $health.emailTest -and $health.emailTest -ne $guest.service.test) -or
        [bool]$health.humanVerification -ne [bool]$guest.service.humanVerification) {
        throw "Inconsistent account, protocol or storage status on $name."
    }
    if ($page.StatusCode -ne 200 -or $page.Content -notmatch '<title>Stealth 账号中心</title>' -or
        ($page.Headers.'Cache-Control' -join ',') -notmatch 'no-store' -or
        ($page.Headers.'Content-Security-Policy' -join ',') -notmatch "frame-ancestors 'none'" -or
        $page.Content -match 'challenges\.cloudflare\.com|static\.cloudflareinsights\.com') {
        throw "Unexpected account landing page or headers on $name."
    }
    $protected = $health.humanVerification -is [bool] -and $health.humanVerification -and $health.emailLogin
    if ($protected) {
        foreach ($client in @('web','desktop')) {
            $view = Invoke-WebRequest @get -Uri "$origin/account/check/$client"
            $parent = if ($client -eq 'web') { 'SAMEORIGIN' } else { 'DENY' }
            if ($view.StatusCode -ne 200 -or $view.Content -notmatch "data-action=.stealth_$client." -or
                $view.Content -notmatch 'https://challenges\.cloudflare\.com/turnstile/v0/api\.js' -or
                ($view.Headers.'X-Frame-Options' -join ',') -cne $parent -or
                ($view.Headers.'Cache-Control' -join ',') -notmatch 'no-store') {
                throw "Unexpected $client verification page on $name."
            }
        }
    }
    if ($Expect -ne 'Inspect' -and (!$protected -or $health.emailTest -isnot [bool] -or
        $guest.service.test -ne ($Expect -eq 'ProtectedTest'))) {
        throw "The active service on $name does not match $Expect. No email was requested."
    }
    [pscustomobject]@{
        Host=$name; Protocol=$health.accountProtocol; Storage=$guest.service.storage
        EmailConfigured=$health.emailLogin; TestSender=$guest.service.test; VerificationConfigured=$protected
    }
}
if (@($checks | Group-Object EmailConfigured,TestSender,VerificationConfigured).Count -ne 1) {
    throw 'The three account hosts are not configured consistently.'
}
$checks
