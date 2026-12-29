# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.

Describe "ReviewUnusedParameter" {
    BeforeAll {
        $RuleName = 'PSReviewUnusedParameter'
        $RuleSeverity = "Warning"
    }

    Context "When there are violations" {
        It "has 1 violation - function with 1 unused parameter" {
            $ScriptDefinition = 'function BadFunc1 { param ($Param1, $Param2) $Param1}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "has 2 violations - function with 2 unused parameters" {
            $ScriptDefinition = 'function BadFunc1 { param ($Param1, $Param2) }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 2
        }

        It "has 1 violation - function with 1 parameter with ValueFromPipeline set to false and `$_ usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $false)] $Param1) process {$_}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "has 1 violation - function with 1 parameter with ValueFromPipeline set to false and `$PSItem usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $false)] $Param1) process {$PSItem}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "has 1 violation - function with 1 parameter with ValueFromPipeline set to true and `$_ usage outside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $true)] $Param1) $_}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "has 1 violation - function with 1 parameter with ValueFromPipeline set to true and `$PSItem usage outside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $true)] $Param1) $PSItem}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "has 1 violation - scriptblock with 1 unused parameter" {
            $ScriptDefinition = '{ param ($Param1) }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It 'reports <Parameter> as unused with body <Body>' -TestCases @(
            @{ Parameter = '$private:Param1'; Body = '' }
            @{ Parameter = '$private:Param1'; Body = '$global:Param1' }
            @{ Parameter = '$private:Param1'; Body = 'function Child { $Param1 }' }
            @{ Parameter = '$private:Param1'; Body = '1 | ForEach-Object -Parallel { $Param1 }' }
            @{ Parameter = '$private:Param1'; Body = '1 | ForEach-Object -Pa { $local:Param1 }' }
            @{ Parameter = '$private:Param1'; Body = '1 | ForEach-Object -Parallel { $private:Param1 }' }
            @{ Parameter = '$private:Param1'; Body = '1 | Where-Object { 1 | ForEach-Object -Parallel { $Param1 } }' }
            @{ Parameter = '${private:env:Param1}'; Body = '$env:Param1' }
        ) {
            $ScriptDefinition = "param ($Parameter); $Body"
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
            $Violations.Extent.Text | Should -BeExactly $Parameter
        }

        It 'does not count <Reference> in a configured command with unknown scope as a private parameter read' -TestCases @(
            @{ Reference = '$Param1' }
            @{ Reference = '$local:Param1' }
            @{ Reference = '$private:Param1' }
        ) {
            $ScriptDefinition = "param (`$private:Param1); Invoke-CustomCommand { $Reference }"
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName -Settings @{
                Rules = @{
                    PSReviewUnusedParameter = @{
                        CommandsToTraverse = @('Invoke-CustomCommand')
                    }
                }
            }
            $Violations.Count | Should -Be 1
            $Violations.Extent.Text | Should -BeExactly '$private:Param1'
        }

        It "doesn't traverse scriptblock scope" {
            $ScriptDefinition = '{ param ($Param1) }; { $Param1 }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

		It "doesn't traverse scriptblock scope for a random command" {
            $ScriptDefinition = '{ param ($Param1) 1..3 | Invoke-Parallel { $Param1 }}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 1
        }

        It "violations have correct rule and severity" {
            $ScriptDefinition = 'function BadFunc1 { param ($Param1, $Param2) $Param1}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Severity | Select-Object -Unique | Should -Be $RuleSeverity
            $Violations.RuleName | Select-Object -Unique | Should -Be $RuleName
        }
    }

    Context "When there are no violations" {
        It "has no violations - function that uses all parameters" {
            $ScriptDefinition = 'function GoodFunc1 { param ($Param1, $Param2) $Param1; $Param2}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It 'does not flag a private parameter read as <Reference> in its declaring scope' -TestCases @(
            @{ Reference = '$param1' }
            @{ Reference = '$local:Param1' }
            @{ Reference = '$private:Param1' }
            @{ Reference = '1 | ForEach-Object { $Param1 }' }
            @{ Reference = '1 | ForEach-Object -Process { $local:Param1 }' }
            @{ Reference = '1 | Where-Object { $private:Param1 }' }
        ) {
            $ScriptDefinition = "param ([string] `$Private:Param1); $Reference"
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations - function with splatting" {
            $ScriptDefinition = 'function GoodFunc1 { param ($Param1) $Splat = @{InputObject = $Param1}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violation - function with 1 parameter with ValueFromPipeline explictly set to true and `$_ usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $true)] $Param1) process {$_}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violation - function with 1 parameter with ValueFromPipeline explictly set to true and `$PSItem usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline = $true)] $Param1) process {$PSItem}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violation - function with 1 parameter with ValueFromPipeline implicitly set to true and `$_ usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline)] $Param1) process{$_}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violation - function with 1 parameter with ValueFromPipeline implicitly set to true and `$PSItem usage inside process block" {
            $ScriptDefinition = 'function BadFunc1 { param ([Parameter(ValueFromPipeline)] $Param1) process{$PSItem}}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations when using PSBoundParameters" {
            $ScriptDefinition = 'function Bound { param ($Param1) Get-Foo @PSBoundParameters }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations when using MyInvocation.BoundParameters" {
            $ScriptDefinition = 'function Bound { param ($Param1) $splat = $MyInvocation.BoundParameters; Get-Foo @splat }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations when using PSCmdlet.MyInvocation.BoundParameters" {
            $ScriptDefinition = 'function Bound { param ($Param1) $splat = $PSCmdlet.MyInvocation.BoundParameters; Get-Foo @splat }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations when parameter is called in child scope" -skip {
            $ScriptDefinition = 'function foo { param ($Param1) function Child { $Param1 } }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

        It "has no violations when case of parameter and variable usage do not match" -skip {
            $ScriptDefinition = 'function foo { param ($Param1, $param2) $param1; $Param2}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

		It "does traverse scriptblock scope for Foreach-Object" {
            $ScriptDefinition = '{ param ($Param1) 1..3 | ForEach-Object { $Param1 }}'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName
            $Violations.Count | Should -Be 0
        }

		It "does traverse scriptblock scope for commands added to the traversal list" {
            $ScriptDefinition = '{ param ($Param1) Invoke-PSFProtectedCommand { $Param1 } }'
            $Violations = Invoke-ScriptAnalyzer -ScriptDefinition $ScriptDefinition -IncludeRule $RuleName -Settings @{
				Rules = @{
					PSReviewUnusedParameter = @{
						CommandsToTraverse = @('Invoke-PSFProtectedCommand')
					}
				}
			}
            $Violations.Count | Should -Be 0
        }
    }
}