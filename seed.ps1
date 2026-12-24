# Builds the solution, starts the order service, and opens the order builder.
# When you exit the builder, the service is stopped.
#
# Usage:  .\seed.ps1
#         .\seed.ps1 -SampleOrders   (also places three sample orders first)
param(
    [string]$BaseUrl = 'http://localhost:5000',
    [switch]$SampleOrders
)

$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot 'PizzaOrder'

function Test-Service {
    try { Invoke-RestMethod "$BaseUrl/menu" -TimeoutSec 2 | Out-Null; $true } catch { $false }
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET 10 SDK is required: https://dotnet.microsoft.com/download' }
if (Test-Service) { throw "Something is already answering at $BaseUrl. Stop it first, or pass -BaseUrl with a free address." }

Write-Host 'Building...'
dotnet build (Join-Path $root 'PizzaOrder.slnx') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

Write-Host "Starting the order service at $BaseUrl..."
$project = '"' + (Join-Path $root 'OrderService') + '"'
$service = Start-Process dotnet -PassThru -WindowStyle Minimized -ArgumentList `
    'run', '--no-build', '--project', $project, '--', '--urls', $BaseUrl
try {
    foreach ($i in 1..30) { if (Test-Service) { break }; Start-Sleep 1 }
    if (-not (Test-Service)) { throw 'The order service did not start.' }

    if ($SampleOrders) {
        $session = "seed-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
        function Place-Order($draft) {
            $quote = Invoke-RestMethod "$BaseUrl/quotes" -Method Post -ContentType application/json -Body ($draft | ConvertTo-Json -Depth 5 -Compress)
            $draft.expectedTotalCents = $quote.totalCents
            $headers = @{ 'Session-Id' = $session; 'Idempotency-Key' = [guid]::NewGuid().ToString() }
            Invoke-RestMethod "$BaseUrl/orders" -Method Post -ContentType application/json -Body ($draft | ConvertTo-Json -Depth 5 -Compress) -Headers $headers
        }
        $placed = @(
            Place-Order @{ items = @(@{ size = 'large'; quantity = 2; toppings = @('pepperoni', 'bacon') }); promoCode = 'SAVE5'; tip = @{ mode = 'percent'; value = 15 } }
            Place-Order @{ items = @(@{ size = 'small'; quantity = 1; toppings = @('onions') }); tip = @{ mode = 'fixed'; value = 3.50 } }
            Place-Order @{ items = @(@{ size = 'medium'; quantity = 1; toppings = @('pineapple', 'pineapple') }); promoCode = 'ILOVEPIZZA' }
        )
        Invoke-RestMethod "$BaseUrl/orders/$($placed[2].orderId)/cancel" -Method Post | Out-Null
        Write-Host 'Sample orders (use "Manage orders" in the builder and paste an ID to look at one):'
        $placed | ForEach-Object { Write-Host "  $($_.orderId)  total $('{0:C2}' -f ($_.quote.totalCents / 100))" }
        Write-Host '  (the last one was cancelled)'
    }

    Write-Host 'Service is ready. Starting the order builder...'
    dotnet run --no-build --project (Join-Path $root 'OrderBuilder') -- $BaseUrl
}
finally {
    if ($service -and -not $service.HasExited) { taskkill /PID $service.Id /T /F | Out-Null }
    Write-Host 'Order service stopped.'
}
