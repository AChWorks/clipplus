# Compare source using parsers already available on GitHub-hosted PowerShell.
# Never execute the input or treat an unrecognized construct as nonfunctional.
param([switch]$PreserveDisplayCopy)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Is-PlainCopy([string]$Value) {
    $plain = $Value.Replace([string][char]0x200C, '').Replace([string][char]0x200D, '')
    return $plain -match '\p{L}' -and $plain -notmatch '[\p{C}{}_]'
}

function CSharp-Signature([string]$Source, [string]$Path, [bool]$Framework) {
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.
        WithLanguageVersion([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Preview).
        WithDocumentationMode([Microsoft.CodeAnalysis.DocumentationMode]::Diagnose)
    if ($Framework) { $options = $options.WithPreprocessorSymbols([string[]]@('NETFRAMEWORK')) }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($Source, $options)
    if (@($tree.GetDiagnostics() | Where-Object Severity -in @('Error','Warning')).Count) {
        throw 'C# syntax or documentation diagnostics'
    }
    $root = $tree.GetRoot()
    # These are the two actual target configurations. Preserve disabled text
    # for any other conditional or source-mapping directive.
    $otherDirective = @($root.DescendantTrivia() | Where-Object {
        $_.IsDirective -and $_.ToFullString().Trim() -cnotmatch '^#(?:if\s+NETFRAMEWORK|else|endif)$'
    }).Count -ne 0
    $signature = [Collections.Generic.List[string]]::new()
    $copies = [Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
    foreach ($token in $root.DescendantTokens()) {
        foreach ($trivia in $token.LeadingTrivia) { Add-CSharpTrivia $signature $trivia $otherDirective }
        $value = $token.Text
        if (-not $PreserveDisplayCopy -and
            $token.RawKind -eq [int][Microsoft.CodeAnalysis.CSharp.SyntaxKind]::StringLiteralToken -and
            $Path -cin @('src/ClipPlus/PopupWindow.Quick.cs','src/ClipPlus/PopupWindow.xaml.cs') -and
            (Is-PlainCopy $token.ValueText)) {
            # Only literal leaves of these display-only assignments. Never
            # normalize a condition, payload, search field, binding or identifier.
            $node = $token.Parent
            while ($node.Parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.ConditionalExpressionSyntax] -and
                ($node.Span.Equals($node.Parent.WhenTrue.Span) -or $node.Span.Equals($node.Parent.WhenFalse.Span))) {
                $node = $node.Parent
            }
            $parent = $node.Parent
            if ($parent -is [Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax] -and
                $parent.RawKind -eq [int][Microsoft.CodeAnalysis.CSharp.SyntaxKind]::SimpleAssignmentExpression -and
                $node.Span.Equals($parent.Right.Span) -and
                $parent.Left.ToString() -cin @('SearchPlaceholder.Text','EmptyLabel.Text','previewPanel.ToolTip')) {
                # Preserve equality/distinction between different state labels.
                if (-not $copies.ContainsKey($token.ValueText)) { $copies.Add($token.ValueText, $copies.Count) }
                $value = 'display-copy:' + $copies[$token.ValueText]
            }
        }
        $signature.Add("token:$($token.RawKind):$value")
        foreach ($trivia in $token.TrailingTrivia) { Add-CSharpTrivia $signature $trivia $otherDirective }
    }
    return ConvertTo-Json -InputObject $signature.ToArray() -Compress
}

function Add-CSharpTrivia($Signature, $Trivia, [bool]$OtherDirective) {
    $kind = [Microsoft.CodeAnalysis.CSharp.SyntaxKind]$Trivia.RawKind
    if ($kind -in @('WhitespaceTrivia','EndOfLineTrivia')) { return }
    if ($kind -in @('SingleLineCommentTrivia','MultiLineCommentTrivia') -and
        $Trivia.ToFullString() -notmatch '<auto-?generated\b') { return }
    if ($kind -eq 'DisabledTextTrivia' -and -not $OtherDirective) { return }
    $Signature.Add("trivia:$($Trivia.RawKind):$($Trivia.ToFullString())")
}

function PowerShell-Signature([string]$Source) {
    $tokens = $null
    $errors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw 'PowerShell syntax diagnostics' }
    $signature = [Collections.Generic.List[string]]::new()
    $signed = $Source -match '(?m)^# SIG # (?:Begin|End) signature block'
    foreach ($token in $tokens) {
        if ($token.Kind -eq 'Comment' -and -not $signed -and $token.Text -notmatch '^\s*#(?:requires\b|!)') { continue }
        # Blank and standalone comment lines are equivalent; keep command
        # boundaries, continuation tokens, here-strings and #Requires.
        if ($token.Kind -eq 'NewLine' -and ($signature.Count -eq 0 -or $signature[-1] -ceq 'NewLine')) { continue }
        if ($token.Kind -eq 'NewLine') { $signature.Add('NewLine'); continue }
        $signature.Add("$($token.Kind):$($token.Text)")
    }
    return ConvertTo-Json -InputObject $signature.ToArray() -Compress
}

$pairs = ConvertFrom-Json -InputObject ([Console]::In.ReadToEnd())
$needsCSharp = @($pairs | Where-Object { $_.path.EndsWith('.cs') }).Count -gt 0
if ($needsCSharp) {
    # PowerShell's existing compiler assemblies; no SDK restore, project
    # compilation, package installation or external parser dependency.
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'))
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'))
}
$equivalent = @(
    foreach ($pair in $pairs) {
        try {
            if ($pair.path.EndsWith('.cs')) {
                $same = (CSharp-Signature $pair.before $pair.path $false) -ceq (CSharp-Signature $pair.after $pair.path $false) -and
                    (CSharp-Signature $pair.before $pair.path $true) -ceq (CSharp-Signature $pair.after $pair.path $true)
            } elseif ($pair.path.EndsWith('.ps1')) {
                $same = (PowerShell-Signature $pair.before) -ceq (PowerShell-Signature $pair.after)
            } else { $same = $false }
            if ($same) { $pair.path }
        } catch {
            [Console]::Error.WriteLine("Content comparison unavailable for $($pair.path): $($_.Exception.Message)")
        }
    }
)
[Console]::WriteLine((ConvertTo-Json -InputObject $equivalent -Compress))
