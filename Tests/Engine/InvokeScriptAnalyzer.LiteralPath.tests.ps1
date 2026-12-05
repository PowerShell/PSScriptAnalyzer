# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

Describe 'Invoke-ScriptAnalyzer literal paths' {
    BeforeEach {
        $literalFile = Join-Path $TestDrive 'demo[1].ps1'
        $patternMatch = Join-Path $TestDrive 'demo1.ps1'
        Set-Content -LiteralPath $literalFile -Value '$value=1'
        Set-Content -LiteralPath $patternMatch -Value '$value=2'
    }

    It 'fixes only the exact file named by LiteralPath' {
        Invoke-ScriptAnalyzer -LiteralPath $literalFile -Fix -Settings CodeFormatting -ErrorAction Stop

        Get-Content -LiteralPath $literalFile | Should -BeExactly '$value = 1'
        Get-Content -LiteralPath $patternMatch | Should -BeExactly '$value=2'
    }

    It 'diagnoses the exact file without Fix' {
        Set-Content -LiteralPath $literalFile -Value 'gci'
        Set-Content -LiteralPath $patternMatch -Value 'gci'

        $diagnostics = Invoke-ScriptAnalyzer -LiteralPath $literalFile -IncludeRule PSAvoidUsingCmdletAliases

        $diagnostics | Should -HaveCount 1
        $diagnostics.ScriptPath | Should -Be $literalFile
    }

    It 'recurses inside a literal directory without expanding its name' {
        $directory = Join-Path $TestDrive 'folder[1]/nested'
        $patternDirectory = Join-Path $TestDrive 'folder1/nested'
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        [IO.Directory]::CreateDirectory($patternDirectory) | Out-Null
        $script = Join-Path $directory 'test.ps1'
        $otherScript = Join-Path $patternDirectory 'test.ps1'
        Set-Content -LiteralPath $script -Value '$value=1'
        Set-Content -LiteralPath $otherScript -Value '$value=2'

        Push-Location $TestDrive
        try {
            Invoke-ScriptAnalyzer -LiteralPath './folder[1]' -Fix -Recurse -Settings CodeFormatting -ErrorAction Stop
        } finally {
            Pop-Location
        }

        Get-Content -LiteralPath $script | Should -BeExactly '$value = 1'
        Get-Content -LiteralPath $otherScript | Should -BeExactly '$value=2'
    }

    It 'reports a missing literal target even when the pattern matches another file' {
        Remove-Item -LiteralPath $literalFile

        { Invoke-ScriptAnalyzer -LiteralPath $literalFile -Fix -Settings CodeFormatting -ErrorAction Stop } |
            Should -Throw -ErrorId 'PathNotFound,Microsoft.Windows.PowerShell.ScriptAnalyzer.Commands.InvokeScriptAnalyzerCommand'
        Get-Content -LiteralPath $patternMatch | Should -BeExactly '$value=2'
    }

    It 'keeps expanding wildcard patterns in Path' {
        Invoke-ScriptAnalyzer -Path $literalFile -Fix -Settings CodeFormatting -ErrorAction Stop

        Get-Content -LiteralPath $literalFile | Should -BeExactly '$value=1'
        Get-Content -LiteralPath $patternMatch | Should -BeExactly '$value = 2'
    }
}
