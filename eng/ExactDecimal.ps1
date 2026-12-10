# ConvertFrom-Json reads JSON numbers as Double, and [decimal] of a Double is exact from PowerShell 7.6 (.NET 10) on:
# 0.020001234 becomes 0.0200012339999999996..., where earlier versions rounded to 15 significant digits. Exact money
# checks therefore compare the number the report wrote: the Double's shortest round-trip text, parsed as a Decimal.
function ConvertTo-ExactDecimal($value) {
    if ($value -is [double] -or $value -is [single]) {
        $invariant = [cultureinfo]::InvariantCulture
        return [decimal]::Parse($value.ToString('R', $invariant), [System.Globalization.NumberStyles]::Float, $invariant)
    }
    return [decimal]$value
}
