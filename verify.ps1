#requires -Version 7.0
param(
    [string] $BaseUrl = 'http://localhost:5000',
    [switch] $TestBrokerRestart
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Assert-Equal($Actual, $Expected, $Scenario) {
    if ($Actual -ne $Expected) {
        throw "Expected $Expected, got $Actual ($Scenario)."
    }
}

function Invoke-Market($Method, $Path, $UserId, $Body = $null, $ExpectedStatus = 200) {
    $request = @{
        Method = $Method
        Uri = "$BaseUrl$Path"
        Headers = @{ user_id = "$UserId" }
        SkipHttpErrorCheck = $true
        StatusCodeVariable = 'status'
        TimeoutSec = 20
    }
    if ($null -ne $Body) {
        $request.ContentType = 'application/json'
        $request.Body = $Body | ConvertTo-Json -Compress
    }
    $result = Invoke-RestMethod @request
    Assert-Equal $status $ExpectedStatus "$Method $Path"
    return $result
}

function Wait-Order($UserId, $OrderId) {
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $order = Invoke-Market GET "/api/orders/$OrderId" $UserId
        if ($order.status -ne 'NEW') {
            return $order
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Order $OrderId is still NEW."
}

$userId = [guid]::NewGuid()
$otherId = [guid]::NewGuid()
Invoke-Market POST '/api/accounts' $userId -ExpectedStatus 201 | Out-Null
Invoke-Market POST '/api/accounts' $userId -ExpectedStatus 409 | Out-Null
Assert-Equal (Invoke-Market GET '/api/accounts/balance' $userId).balance 0 'initial balance'
Invoke-Market POST '/api/accounts/top-ups' $userId @{ amount = 100.25 } | Out-Null
Invoke-Market POST '/api/accounts/top-ups' $userId @{ amount = 0.001 } 400 | Out-Null

$paid = Invoke-Market POST '/api/orders' $userId @{ amount = 20.25; description = 'Paid' } 201
Assert-Equal $paid.status NEW 'initial status'
Assert-Equal (Wait-Order $userId $paid.id).status FINISHED 'paid'
Invoke-Market GET "/api/orders/$($paid.id)" $otherId -ExpectedStatus 404 | Out-Null
$listed = @(Invoke-Market GET '/api/orders' $userId)
Assert-Equal $listed[0].id $paid.id 'order list'
$otherOrders = @(Invoke-Market GET '/api/orders' $otherId)
Assert-Equal $otherOrders.Count 0 'order list privacy'

$unpaid = Invoke-Market POST '/api/orders' $userId @{ amount = 100; description = 'Too expensive' } 201
$cancelled = Wait-Order $userId $unpaid.id
Assert-Equal $cancelled.status CANCELLED 'insufficient funds status'
Assert-Equal $cancelled.failureReason INSUFFICIENT_FUNDS 'insufficient funds reason'
$noAccount = Invoke-Market POST '/api/orders' $otherId @{ amount = 1; description = 'No account' } 201
Assert-Equal (Wait-Order $otherId $noAccount.id).failureReason ACCOUNT_NOT_FOUND 'missing account'

Invoke-Market POST '/api/accounts/top-ups' $userId @{ amount = 20 } | Out-Null
$headers = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes('market:market')) }
foreach ($order in @($paid, $unpaid)) {
    $message = @{
        routing_key = 'vyshmarket.payment.requested'
        properties = @{ message_id = $order.id; delivery_mode = 2; content_type = 'application/json' }
        payload = @{ orderId = $order.id; userId = "$userId"; amount = $order.amount } | ConvertTo-Json -Compress
        payload_encoding = 'string'
    }
    $replay = Invoke-RestMethod -Method Post -Uri 'http://localhost:15672/api/exchanges/%2F/amq.default/publish' `
        -Headers $headers -ContentType 'application/json' -Body ($message | ConvertTo-Json -Compress) -TimeoutSec 10
    Assert-Equal $replay.routed $true 'duplicate published'
}
# The following request enters the same queue after both replays.
$barrier = Invoke-Market POST '/api/orders' $userId @{ amount = 1; description = 'Replay barrier' } 201
Assert-Equal (Wait-Order $userId $barrier.id).status FINISHED 'replay barrier'
Assert-Equal (Invoke-Market GET '/api/accounts/balance' $userId).balance 99 'duplicate has no effect'
Assert-Equal (Invoke-Market GET "/api/orders/$($unpaid.id)" $userId).status CANCELLED 'duplicate preserves refusal'

# Parallel credits and payment requests all have sufficient funds.
$mixed = 1..16 | ForEach-Object -ThrottleLimit 16 -Parallel {
    $credit = $_ % 2 -eq 0
    $path = if ($credit) { '/api/accounts/top-ups' } else { '/api/orders' }
    $body = if ($credit) { @{ amount = 3 } } else { @{ amount = 5; description = 'Concurrent order' } }
    $result = Invoke-RestMethod -Method Post -Uri ($using:BaseUrl + $path) -TimeoutSec 20 `
        -Headers @{ user_id = "$using:userId" } -ContentType 'application/json' -Body ($body | ConvertTo-Json -Compress)
    if (!$credit) { $result.id }
}
Assert-Equal $mixed.Count 8 'concurrent orders created'
foreach ($orderId in $mixed) {
    Assert-Equal (Wait-Order $userId $orderId).status FINISHED 'concurrent payment'
}
Assert-Equal (Invoke-Market GET '/api/accounts/balance' $userId).balance 83 'concurrent balance'

$competing = 1..5 | ForEach-Object -ThrottleLimit 5 -Parallel {
    $result = Invoke-RestMethod -Method Post -Uri "$using:BaseUrl/api/orders" -TimeoutSec 20 `
        -Headers @{ user_id = "$using:userId" } -ContentType 'application/json' `
        -Body '{"amount":25,"description":"Competing payment"}'
    $result.id
}
Assert-Equal $competing.Count 5 'competing orders created'
$statuses = foreach ($orderId in $competing) { (Wait-Order $userId $orderId).status }
Assert-Equal @($statuses -eq 'FINISHED').Count 3 'paid without overdraft'
Assert-Equal @($statuses -eq 'CANCELLED').Count 2 'cancelled without overdraft'
Assert-Equal (Invoke-Market GET '/api/accounts/balance' $userId).balance 8 'balance without overdraft'

if ($TestBrokerRestart) {
    Push-Location $PSScriptRoot
    try {
        docker compose stop rabbitmq
        try {
            $delayed = Invoke-Market POST '/api/orders' $userId @{ amount = 1; description = 'Broker offline' } 201
            Assert-Equal (Invoke-Market GET "/api/orders/$($delayed.id)" $userId).status NEW 'broker offline'
        }
        finally {
            docker compose start rabbitmq
        }
        Assert-Equal (Wait-Order $userId $delayed.id).status FINISHED 'broker restarted'
        Assert-Equal (Invoke-Market GET '/api/accounts/balance' $userId).balance 7 'balance after recovery'
    }
    finally {
        Pop-Location
    }
}

Write-Host 'VyshMarket checks passed.'
