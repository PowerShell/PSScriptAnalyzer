// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Management.Automation.Language;
using Microsoft.Windows.PowerShell.ScriptAnalyzer.Generic;
#if !CORECLR
using System.ComponentModel.Composition;
#endif
using System.Globalization;
using System.Linq;
using System.Management.Automation;

namespace Microsoft.Windows.PowerShell.ScriptAnalyzer.BuiltinRules
{
    /// <summary>
    /// AvoidAlias: Check if cmdlet alias is used.
    /// </summary>
#if !CORECLR
    [Export(typeof(IScriptRule))]
#endif
    public class AvoidAlias : IScriptRule
    {
        private sealed class FunctionAnalysisContext
        {
            public Dictionary<ScriptBlockAst, Dictionary<string, List<FunctionDefinitionAst>>> FunctionNameIndex { get; set; }

            public Dictionary<CommandAst, bool?> ScriptDefinedFunctionCache { get; } = new Dictionary<CommandAst, bool?>();

            public Dictionary<ScriptBlockAst, bool?> CallerScopedScriptBlockCache { get; } = new Dictionary<ScriptBlockAst, bool?>();

            public Dictionary<ScriptBlockAst, bool?> IsolatedRunspaceScriptBlockCache { get; } = new Dictionary<ScriptBlockAst, bool?>();

            public Dictionary<FunctionDefinitionAst, bool> PipelineOutputBeforeFunctionCache { get; } = new Dictionary<FunctionDefinitionAst, bool>();

            public void ClearCaches()
            {
                ScriptDefinedFunctionCache.Clear();
                CallerScopedScriptBlockCache.Clear();
                IsolatedRunspaceScriptBlockCache.Clear();
                PipelineOutputBeforeFunctionCache.Clear();
            }
        }

        private readonly string allowListArgName = "allowlist";
        // keep legacy argument name for next version to allow customers to transition but remove later
        private readonly string allowListLegacyArgName = "whitelist";
        private bool isPropertiesSet;
        public List<string> AllowList { get; private set; }

        public AvoidAlias()
        {
            isPropertiesSet = false;
        }

        /// <summary>
        /// Configure the rule.
        ///
        /// Sets the allowlist of this rule
        /// </summary>
        private void SetProperties()
        {
            AllowList = new List<string>();
            isPropertiesSet = true;
            Dictionary<string, object> ruleArgs = Helper.Instance.GetRuleArguments(GetName());
            if (ruleArgs == null)
            {
                return;
            }
            object objLegacy = null;
            if (!ruleArgs.TryGetValue(allowListArgName, out object obj) &&
                !ruleArgs.TryGetValue(allowListLegacyArgName, out objLegacy))
            {
                return;
            }
            // Fallback for object from legacy allowlist argument name 
            if (obj == null) {
                obj = objLegacy;
            }
            IEnumerable<string> aliases = obj as IEnumerable<string>;
            if (aliases == null)
            {
                // try with enumerable objects
                var enumerableObjs = obj as IEnumerable<object>;
                if (enumerableObjs == null)
                {
                    return;
                }
                foreach (var x in enumerableObjs)
                {
                    var y = x as string;
                    if (y == null)
                    {
                        return;
                    }
                    else
                    {
                        AllowList.Add(y);
                    }
                }
            }
            else
            {
                AllowList.AddRange(aliases);
            }
        }

        /// <summary>
        /// AnalyzeScript: Analyze the script to check if cmdlet alias is used.
        /// </summary>
        public IEnumerable<DiagnosticRecord> AnalyzeScript(Ast ast, string fileName)
        {
            if (ast == null) throw new ArgumentNullException(Strings.NullAstErrorMessage);
            if (!isPropertiesSet)
            {
                SetProperties();
            }
            // Finds all CommandAsts.
            IEnumerable<Ast> foundAsts = ast.FindAll(testAst => testAst is CommandAst, true);
            FunctionAnalysisContext functionAnalysis = GetFunctionNameIndex(ast);

            // Iterates all CommandAsts and check the command name.
            foreach (CommandAst cmdAst in foundAsts)
            {
                // Check if the command ast should be ignored
                if (IgnoreCommandast(cmdAst))
                {
                    continue;
                }

                string commandName = cmdAst.GetCommandName();

                // Handles the exception caused by commands like, {& $PLINK $args 2> $TempErrorFile}.
                // You can also review the remark section in following document,
                // MSDN: CommandAst.GetCommandName Method
                if (commandName == null
                    || AllowList.Contains<string>(commandName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                string cmdletNameIfCommandNameWasAlias = Helper.Instance.GetCmdletNameFromAlias(commandName);
                bool isDscResourceDeclaration = IsDscResourceDeclaration(cmdAst, functionAnalysis);
                if (isDscResourceDeclaration && String.IsNullOrEmpty(cmdletNameIfCommandNameWasAlias))
                {
                    continue;
                }

                if (!String.IsNullOrEmpty(cmdletNameIfCommandNameWasAlias))
                {
                    yield return new DiagnosticRecord(
                        string.Format(CultureInfo.CurrentCulture, Strings.AvoidUsingCmdletAliasesError, commandName, cmdletNameIfCommandNameWasAlias),
                        GetCommandExtent(cmdAst),
                        GetName(),
                        DiagnosticSeverity.Warning,
                        fileName,
                        commandName,
                        suggestedCorrections: GetCorrectionExtent(cmdAst, cmdletNameIfCommandNameWasAlias));
                    // do not continue the search, but go to the next command
                    continue;
                }

                // If we find match of any kind, do not continue with the Get-{commandname} check
                if (Helper.Instance.GetCommandInfo(commandName) != null || IsScriptDefinedFunction(cmdAst, functionAnalysis)) {
                    continue;
                }

                var commdNameWithGetPrefix = $"Get-{commandName}";
                var cmdletNameIfCommandWasMissingGetPrefix = Helper.Instance.GetCommandInfo(name: commdNameWithGetPrefix,
                    commandType: CommandTypes.Cmdlet | CommandTypes.Function | CommandTypes.Script);
                if (cmdletNameIfCommandWasMissingGetPrefix != null)
                {
                    if (commandName.Equals("process", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return new DiagnosticRecord(
                            Strings.InvalidSyntaxAroundProcessBlockError,
                            GetCommandExtent(cmdAst),
                            "InvalidSyntaxAroundProcessBlock",
                            DiagnosticSeverity.ParseError,
                            fileName,
                            commandName);
                    }
                    else
                    {
                        yield return new DiagnosticRecord(
                            string.Format(CultureInfo.CurrentCulture, Strings.AvoidUsingCmdletAliasesMissingGetPrefixError, commandName, commdNameWithGetPrefix),
                            GetCommandExtent(cmdAst),
                            GetName(),
                            DiagnosticSeverity.Warning,
                            fileName,
                            commandName,
                            suggestedCorrections: GetCorrectionExtent(cmdAst, commdNameWithGetPrefix));
                    }
                }

            }
        }

        /// <summary>
        /// Checks commandast of the form "[commandElement0] = [CommandElement2]". This typically occurs in a DSC configuration.
        /// </summary>
        private bool IgnoreCommandast(CommandAst cmdAst)
        {
            if (cmdAst.CommandElements.Count == 3)
            {
                var element = cmdAst.CommandElements[1] as StringConstantExpressionAst;
                if (element != null && element.Value.Equals("="))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsDscResourceDeclaration(
            CommandAst cmdAst,
            FunctionAnalysisContext functionAnalysis)
        {
            bool hasConfigurationAncestor = false;
            for (Ast parent = cmdAst.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ConfigurationDefinitionAst)
                {
                    hasConfigurationAncestor = true;
                    break;
                }

                if (parent is FunctionDefinitionAst
                    || parent is HashtableAst
                    || parent is AssignmentStatementAst
                    || parent is ParenExpressionAst
                    || parent is SubExpressionAst
                    || parent is ArrayExpressionAst)
                {
                    return false;
                }
            }

            if (!hasConfigurationAncestor || GetDscResourceBody(cmdAst) == null
                || !IsDscResourceCommand(cmdAst, functionAnalysis))
            {
                return false;
            }

            for (Ast parent = cmdAst.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ConfigurationDefinitionAst)
                {
                    return true;
                }

                if (parent is FunctionDefinitionAst
                    || parent is HashtableAst
                    || parent is AssignmentStatementAst
                    || parent is ParenExpressionAst
                    || parent is SubExpressionAst
                    || parent is ArrayExpressionAst)
                {
                    return false;
                }

                if (parent is CommandExpressionAst commandExpression
                    && (!(commandExpression.Expression is ScriptBlockExpressionAst body)
                        || !IsFollowingLineDscResourceBody(body, functionAnalysis)))
                {
                    return false;
                }

                // Script resource properties contain executable code, not resource declarations.
                if (parent is ScriptBlockExpressionAst scriptBlock)
                {
                    if (scriptBlock.Parent is CommandAst enclosingCommand)
                    {
                        if (GetDscResourceBody(enclosingCommand) != scriptBlock
                            || !IsDscResourceCommand(enclosingCommand, functionAnalysis))
                        {
                            return false;
                        }
                    }
                    else if (!(scriptBlock.Parent is ConfigurationDefinitionAst)
                        && !(scriptBlock.Parent is DynamicKeywordStatementAst)
                        && !(scriptBlock.Parent is CommandExpressionAst))
                    {
                        return false;
                    }
                }
            }

            return false;
        }

        private bool IsFollowingLineDscResourceBody(
            ScriptBlockExpressionAst body,
            FunctionAnalysisContext functionAnalysis)
        {
            return GetFollowingLineDscResourceDeclaration(body, functionAnalysis) != null;
        }

        private CommandAst GetFollowingLineDscResourceDeclaration(
            ScriptBlockExpressionAst body,
            FunctionAnalysisContext functionAnalysis)
        {
            if (!(body.Parent is CommandExpressionAst bodyExpression)
                || !(bodyExpression.Parent is PipelineAst bodyPipeline)
                || bodyPipeline.PipelineElements.Count != 1
                || bodyPipeline.PipelineElements[0] != bodyExpression)
            {
                return null;
            }

            Ast statement = bodyPipeline;
            for (Ast parent = bodyPipeline.Parent; parent != null; parent = parent.Parent)
            {
                var statements = (parent as NamedBlockAst)?.Statements
                    ?? (parent as StatementBlockAst)?.Statements;
                if (statements == null)
                {
                    statement = parent;
                    continue;
                }

                int index = statements.IndexOf(statement as StatementAst);
                if (index <= 0 || !(statements[index - 1] is PipelineAst declarationPipeline)
                    || declarationPipeline.PipelineElements.Count != 1
                    || !(declarationPipeline.PipelineElements[0] is CommandAst declaration))
                {
                    return null;
                }

                return GetDscResourceBody(declaration) == body
                    && IsDscResourceCommand(declaration, functionAnalysis)
                    ? declaration
                    : null;
            }

            return null;
        }

        private bool IsDscResourceCommand(
            CommandAst cmdAst,
            FunctionAnalysisContext functionAnalysis)
        {
            string commandName = cmdAst.GetCommandName();
            return !IsScriptDefinedFunction(cmdAst, functionAnalysis)
                && String.IsNullOrEmpty(Helper.Instance.GetCmdletNameFromAlias(commandName))
                && (String.Equals(commandName, "Node", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(commandName, "Script", StringComparison.OrdinalIgnoreCase)
                    || Helper.Instance.GetCommandInfo(commandName) == null);
        }

        private bool IsScriptDefinedFunction(
            CommandAst cmdAst,
            FunctionAnalysisContext functionAnalysis)
        {
            string originalCommandName = cmdAst.GetCommandName();
            if (originalCommandName != null && originalCommandName.IndexOf('\\') >= 0)
            {
                return false;
            }

            string commandName = GetCallbackCommandName(cmdAst);
            if (commandName == null)
            {
                return false;
            }

            if (functionAnalysis.ScriptDefinedFunctionCache.TryGetValue(cmdAst, out bool? cachedResult))
            {
                return cachedResult.GetValueOrDefault();
            }

            functionAnalysis.ScriptDefinedFunctionCache[cmdAst] = null;
            ScriptBlockAst currentScope = null;
            for (Ast parent = cmdAst.Parent; parent != null; parent = parent.Parent)
            {
#if CORECLR
                if (parent is PipelineAst pipeline && pipeline.Background)
                {
                    break;
                }
#endif

                if (parent is ScriptBlockAst scope)
                {
                    if (currentScope == null && !IsCallerScopedScriptBlock(scope, functionAnalysis))
                    {
                        currentScope = scope;
                    }

                    if (functionAnalysis.FunctionNameIndex.TryGetValue(
                        scope,
                        out Dictionary<string, List<FunctionDefinitionAst>> functionNames)
                        && functionNames.TryGetValue(commandName, out List<FunctionDefinitionAst> functionDefinitions)
                        && functionDefinitions.Any(function =>
                            !IsDescendantOf(function, cmdAst)
                            && !IsFunctionDeclaredInSamePipelineCallback(function, cmdAst, functionAnalysis)
                            && (!function.Name.StartsWith("private:", StringComparison.OrdinalIgnoreCase)
                                || currentScope == scope)
                            && !IsFunctionDeclaredAfterCommand(function, cmdAst, currentScope, functionAnalysis)))
                    {
                        functionAnalysis.ScriptDefinedFunctionCache[cmdAst] = true;
                        return true;
                    }

                    if (IsIsolatedRunspaceScriptBlock(scope, functionAnalysis))
                    {
                        break;
                    }
                }
            }

            functionAnalysis.ScriptDefinedFunctionCache[cmdAst] = false;
            return false;
        }

        private bool IsFunctionDeclaredAfterCommand(
            FunctionDefinitionAst function,
            CommandAst cmdAst,
            ScriptBlockAst commandScope,
            FunctionAnalysisContext functionAnalysis)
        {
            if (commandScope == null)
            {
                return false;
            }

            ScriptBlockAst functionScope = GetFunctionScope(function, functionAnalysis);
            if (functionScope == null)
            {
                return false;
            }

            ScriptBlockAst initializationScope = GetJobInitializationScope(function, functionAnalysis, functionScope);
            if (initializationScope != null)
            {
                if (commandScope == functionScope || IsDescendantOf(commandScope, functionScope))
                {
                    return false;
                }

                if (commandScope == initializationScope)
                {
                    functionScope = initializationScope;
                }
                else if (IsDescendantOf(commandScope, initializationScope))
                {
                    functionScope = initializationScope;
                }
            }

            CommandAst immediateInvocation = null;
            if (commandScope != functionScope
                && !IsImmediatelyInvokedChildScope(commandScope, functionScope, functionAnalysis, out immediateInvocation))
            {
                return false;
            }

            if (IsFunctionDeclaredAfterPipelineOutput(function, cmdAst, functionAnalysis))
            {
                return true;
            }

            if (IsEagerlyEvaluatedBeforeCallback(function, cmdAst, functionAnalysis))
            {
                return true;
            }

            if (TryGetNearestSharedExecutionBlock(function, cmdAst, functionAnalysis, out ScriptBlockAst sharedExecutionBlock))
            {
                int sharedFunctionPhase = GetNamedBlockExecutionPhase(function, sharedExecutionBlock);
                int sharedCommandPhase = GetNamedBlockExecutionPhase(cmdAst, sharedExecutionBlock);
                if (sharedFunctionPhase >= 0
                    && sharedCommandPhase >= 0
                    && sharedFunctionPhase != sharedCommandPhase)
                {
                    return sharedFunctionPhase > sharedCommandPhase;
                }
            }

            int functionNamedBlockPhase = GetNamedBlockExecutionPhase(
                function,
                functionAnalysis,
                out ScriptBlockAst functionExecutionBlock);
            GetNamedBlockExecutionPhase(cmdAst, functionAnalysis, out ScriptBlockAst commandOwnExecutionBlock);
            bool sharesExecutionBlock = functionExecutionBlock != null
                && functionExecutionBlock == commandOwnExecutionBlock;
            int commandNamedBlockPhase = GetNamedBlockExecutionPhase(
                sharesExecutionBlock ? cmdAst : immediateInvocation ?? cmdAst,
                functionAnalysis,
                out ScriptBlockAst commandExecutionBlock);
            if (functionExecutionBlock != null
                && functionExecutionBlock == commandExecutionBlock
                && functionNamedBlockPhase >= 0
                && commandNamedBlockPhase >= 0
                && functionNamedBlockPhase != commandNamedBlockPhase)
            {
                return functionNamedBlockPhase > commandNamedBlockPhase;
            }

            CommandAst functionScopeInvocation = GetFunctionScopeInvocation(function, functionScope);
            if (functionScopeInvocation != null && functionExecutionBlock != commandExecutionBlock)
            {
                int callerNamedBlockPhase = GetNamedBlockExecutionPhase(
                    functionScopeInvocation,
                    functionAnalysis,
                    out ScriptBlockAst callerExecutionBlock);
                if (callerExecutionBlock == commandExecutionBlock
                    && callerNamedBlockPhase >= 0
                    && commandNamedBlockPhase >= 0
                    && callerNamedBlockPhase != commandNamedBlockPhase)
                {
                    return callerNamedBlockPhase > commandNamedBlockPhase;
                }
            }

            if (TryGetNearestSharedForEachObjectExecutionPhase(
                function,
                cmdAst,
                out int functionPhase,
                out int commandPhase)
                && functionPhase != commandPhase)
            {
                return functionPhase > commandPhase;
            }

            if (TryGetForStatementExecutionPhase(
                function,
                cmdAst,
                out functionPhase,
                out commandPhase)
                && functionPhase != commandPhase)
            {
                return functionPhase > commandPhase;
            }

            if (IsFunctionDeclaredBeforeCommandInPipelineCallbacks(function, cmdAst, functionAnalysis))
            {
                return false;
            }

            int commandExecutionOffset = immediateInvocation == null || sharesExecutionBlock
                ? cmdAst.Extent.StartOffset
                : immediateInvocation.Extent.StartOffset;
            bool sharesInvocationScope = immediateInvocation != null
                && immediateInvocation == functionScopeInvocation;
            if (sharesInvocationScope)
            {
                commandExecutionOffset = cmdAst.Extent.StartOffset;
            }

            int functionExecutionOffset = functionScopeInvocation != null
                && functionExecutionBlock != commandExecutionBlock
                && !sharesInvocationScope
                ? functionScopeInvocation.Extent.StartOffset
                : function.Extent.StartOffset;
            return functionExecutionOffset > commandExecutionOffset;
        }

        private bool IsFunctionDeclaredAfterPipelineOutput(
            FunctionDefinitionAst function,
            CommandAst command,
            FunctionAnalysisContext functionAnalysis)
        {
            CommandAst functionCallback = GetCallerScopedCallbackCommand(function, functionAnalysis);
            CommandAst commandCallback = GetCallerScopedCallbackCommand(command, functionAnalysis);
            if (functionCallback == null
                || commandCallback == null
                || GetPipelineCallbackExecutionPhase(command, commandCallback) == 3
                || !IsForEachObjectCommand(GetCallbackCommandName(functionCallback)))
            {
                return false;
            }

            List<PipelineAst> commandPipelines = GetContainingPipelines(commandCallback);
            foreach (PipelineAst pipeline in GetContainingPipelines(functionCallback))
            {
                if (!commandPipelines.Contains(pipeline))
                {
                    continue;
                }

                Ast functionElement = GetPipelineElement(pipeline, functionCallback);
                Ast commandElement = GetPipelineElement(pipeline, commandCallback);
                if (functionElement != null
                    && commandElement != null
                    && GetPipelineElementIndex(pipeline, functionElement)
                        < GetPipelineElementIndex(pipeline, commandElement))
                {
                    return HasPipelineOutputBeforeFunction(function, functionCallback, functionAnalysis);
                }
            }

            return false;
        }

        private bool HasPipelineOutputBeforeFunction(
            FunctionDefinitionAst function,
            CommandAst callbackCommand,
            FunctionAnalysisContext functionAnalysis)
        {
            if (functionAnalysis.PipelineOutputBeforeFunctionCache.TryGetValue(function, out bool cachedResult))
            {
                return cachedResult;
            }

            ScriptBlockExpressionAst functionScriptBlock = null;
            for (Ast current = function; current != null; current = current.Parent)
            {
                if (current is ScriptBlockAst scope
                    && scope.Parent is ScriptBlockExpressionAst scriptBlock
                    && GetScriptBlockCommand(scriptBlock) == callbackCommand)
                {
                    functionScriptBlock = scriptBlock;
                    break;
                }
            }

            if (functionScriptBlock == null)
            {
                functionAnalysis.PipelineOutputBeforeFunctionCache[function] = false;
                return false;
            }

            int functionPhase = GetPipelineCallbackExecutionPhase(function, callbackCommand);
            List<ScriptBlockExpressionAst> positionalCallbacks = GetForEachObjectCallbackScriptBlocks(callbackCommand);
            bool inferPositionalPhases = positionalCallbacks.Count > 1
                && !HasExplicitForEachObjectBeginOrEnd(callbackCommand);
            foreach (ScriptBlockExpressionAst scriptBlock in callbackCommand
                .FindAll(ast => ast is ScriptBlockExpressionAst, false)
                .OfType<ScriptBlockExpressionAst>())
            {
                string parameterName = GetScriptBlockParameterName(callbackCommand, scriptBlock);
                if (inferPositionalPhases && positionalCallbacks[0] == scriptBlock)
                {
                    parameterName = "Begin";
                }
                else if (inferPositionalPhases
                    && positionalCallbacks.Count > 2
                    && positionalCallbacks[positionalCallbacks.Count - 1] == scriptBlock)
                {
                    parameterName = "End";
                }

                int callbackPhase = IsParameter(parameterName, "Begin") ? 0
                    : IsParameter(parameterName, "Process") ? 1
                    : IsParameter(parameterName, "RemainingScripts") ? 2
                    : IsParameter(parameterName, "End") ? 3
                    : Int32.MaxValue;
                bool hasOutputBeforeFunction = scriptBlock == functionScriptBlock
                    ? HasPotentialPipelineOutput(scriptBlock.ScriptBlock, function.Extent.StartOffset)
                    : callbackPhase < functionPhase
                        && HasPotentialPipelineOutput(scriptBlock.ScriptBlock, Int32.MaxValue);
                if (hasOutputBeforeFunction)
                {
                    functionAnalysis.PipelineOutputBeforeFunctionCache[function] = true;
                    return true;
                }
            }

            functionAnalysis.PipelineOutputBeforeFunctionCache[function] = false;
            return false;
        }

        private bool HasPotentialPipelineOutput(ScriptBlockAst scriptBlock, int beforeOffset)
        {
            return scriptBlock.FindAll(
                ast => ast is PipelineAst pipeline
                    && pipeline.Extent.StartOffset < beforeOffset
                    && IsPipelineOutputStatement(pipeline, scriptBlock),
                false).Any();
        }

        private bool IsPipelineOutputStatement(PipelineAst pipeline, ScriptBlockAst scriptBlock)
        {
            for (Ast current = pipeline.Parent; current != null && current != scriptBlock; current = current.Parent)
            {
                var statements = (current as NamedBlockAst)?.Statements
                    ?? (current as StatementBlockAst)?.Statements;
                if (statements != null)
                {
                    return statements.Contains(pipeline)
                        && !IsPipelineOutputSuppressed(pipeline);
                }
            }

            return false;
        }

        private bool IsPipelineOutputSuppressed(PipelineAst pipeline)
        {
            CommandBaseAst lastElement = pipeline.PipelineElements.LastOrDefault();
            if (lastElement is CommandAst commandAst
                && IsParameter(GetCallbackCommandName(commandAst), "Out-Null"))
            {
                return true;
            }

            if (lastElement.Redirections.OfType<FileRedirectionAst>().Any(redirection =>
                (redirection.FromStream == RedirectionStream.Output
                    || redirection.FromStream == RedirectionStream.All)
                && redirection.Location is VariableExpressionAst variable
                && IsParameter(variable.VariablePath.UserPath, "null")))
            {
                return true;
            }

            return lastElement is CommandExpressionAst commandExpression
                && commandExpression.Expression is ConvertExpressionAst convertExpression
                && (IsParameter(convertExpression.Type.TypeName.FullName, "void")
                    || IsParameter(convertExpression.Type.TypeName.FullName, "System.Void"));
        }

        private bool IsFunctionDeclaredBeforeCommandInPipelineCallbacks(
            FunctionDefinitionAst function,
            CommandAst command,
            FunctionAnalysisContext functionAnalysis)
        {
            CommandAst functionCallback = GetCallerScopedCallbackCommand(function, functionAnalysis);
            CommandAst commandCallback = GetCallerScopedCallbackCommand(command, functionAnalysis);
            if (functionCallback == null || commandCallback == null)
            {
                return false;
            }

            List<PipelineAst> commandPipelines = GetContainingPipelines(commandCallback);
            foreach (PipelineAst pipeline in GetContainingPipelines(functionCallback))
            {
                if (!commandPipelines.Contains(pipeline))
                {
                    continue;
                }

                Ast functionElement = GetPipelineElement(pipeline, functionCallback);
                Ast commandElement = GetPipelineElement(pipeline, commandCallback);
                if (functionElement != null
                    && commandElement != null
                    && functionElement != commandElement)
                {
                    return IsPipelineCallbackExecutedBefore(
                        function,
                        functionCallback,
                        functionElement,
                        command,
                        commandCallback,
                        commandElement,
                        pipeline);
                }
            }

            return false;
        }

        private bool IsFunctionDeclaredInSamePipelineCallback(
            FunctionDefinitionAst function,
            CommandAst cmdAst,
            FunctionAnalysisContext functionAnalysis)
        {
            for (Ast current = function; current != null; current = current.Parent)
            {
                if (!(current is ScriptBlockAst scope)
                    || !(scope.Parent is ScriptBlockExpressionAst scriptBlock))
                {
                    continue;
                }

                CommandAst invocation = GetScriptBlockCommand(scriptBlock);
                bool directlyInvoked = invocation != null
                    && (invocation.InvocationOperator == TokenKind.Ampersand
                        || invocation.InvocationOperator == TokenKind.Dot)
                    && invocation.CommandElements.Count > 0
                    && UnwrapParenthesizedExpression(invocation.CommandElements[0]) == scriptBlock;
                if (invocation == null
                    || (!directlyInvoked
                        && !IsCallerScopedScriptBlock(scope, functionAnalysis)
                        && !IsSynchronousInvokeCommandScriptBlock(scope, functionAnalysis)))
                {
                    continue;
                }

                PipelineAst pipeline = GetContainingPipelines(invocation).FirstOrDefault();
                if (pipeline != null)
                {
                    Ast invocationElement = GetPipelineElement(pipeline, invocation);
                    Ast commandElement = GetPipelineElement(pipeline, cmdAst);
                    if (invocationElement != null
                        && commandElement != null
                        && invocationElement != commandElement)
                    {
                        CommandAst commandCallback = GetCallerScopedCallbackCommand(cmdAst, functionAnalysis);
                        if (commandCallback != null
                            && IsPipelineCallbackExecutedBefore(
                                function,
                                invocation,
                                invocationElement,
                                cmdAst,
                                commandCallback,
                                commandElement,
                                pipeline))
                        {
                            continue;
                        }

                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsPipelineCallbackExecutedBefore(
            Ast first,
            CommandAst firstCallbackCommand,
            Ast firstElement,
            Ast second,
            CommandAst secondCallbackCommand,
            Ast secondElement,
            PipelineAst pipeline)
        {
            int firstPhase = GetPipelineCallbackExecutionPhase(first, firstCallbackCommand);
            int secondPhase = GetPipelineCallbackExecutionPhase(second, secondCallbackCommand);
            int firstElementIndex = GetPipelineElementIndex(pipeline, firstElement);
            int secondElementIndex = GetPipelineElementIndex(pipeline, secondElement);
            if (firstElementIndex < 0 || secondElementIndex < 0)
            {
                return false;
            }

            return firstPhase < secondPhase
                || (firstElementIndex < secondElementIndex
                    && (firstPhase == secondPhase
                        || (firstPhase > secondPhase && secondPhase == 1)));
        }

        private int GetPipelineCallbackExecutionPhase(Ast ast, CommandAst callbackCommand)
        {
            Tuple<CommandAst, int, int> callback = GetForEachObjectExecutionPhases(ast)
                .FirstOrDefault(candidate => candidate.Item1 == callbackCommand);
            return callback?.Item2 ?? 1;
        }

        private bool IsEagerlyEvaluatedBeforeCallback(
            FunctionDefinitionAst function,
            CommandAst command,
            FunctionAnalysisContext functionAnalysis)
        {
            CommandAst callbackCommand = GetCallerScopedCallbackCommand(function, functionAnalysis);
            if (callbackCommand == null)
            {
                return false;
            }

            for (Ast current = command.Parent; current != null; current = current.Parent)
            {
                if (current is ScriptBlockAst scope
                    && (!IsDirectlyInvokedScriptBlock(scope)
                        || (scope.Parent is ScriptBlockExpressionAst scriptBlock
                            && GetScriptBlockCommand(scriptBlock) == callbackCommand)))
                {
                    return false;
                }

                if (current == callbackCommand)
                {
                    return true;
                }
            }

            return false;
        }

        private Ast GetPipelineElement(PipelineAst pipeline, Ast ast)
        {
            for (Ast current = ast; current != null && current != pipeline; current = current.Parent)
            {
                if (current.Parent == pipeline)
                {
                    return current;
                }
            }

            return null;
        }

        private int GetPipelineElementIndex(PipelineAst pipeline, Ast element)
        {
            for (int i = 0; i < pipeline.PipelineElements.Count; i++)
            {
                if (pipeline.PipelineElements[i] == element)
                {
                    return i;
                }
            }

            return -1;
        }

        private List<PipelineAst> GetContainingPipelines(Ast ast)
        {
            var pipelines = new List<PipelineAst>();
            for (Ast parent = ast; parent != null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst && parent != ast)
                {
                    break;
                }

                if (parent is PipelineAst pipeline)
                {
                    pipelines.Add(pipeline);
                }
            }

            return pipelines;
        }

        private bool TryGetForStatementExecutionPhase(
            Ast function,
            Ast command,
            out int functionPhase,
            out int commandPhase)
        {
            functionPhase = -1;
            commandPhase = -1;
            for (Ast parent = function; parent != null; parent = parent.Parent)
            {
                if (!(parent is ForStatementAst forStatement)
                    || forStatement.Iterator == null)
                {
                    continue;
                }

                if (IsDescendantOf(function, forStatement.Body)
                    && IsDescendantOf(command, forStatement.Iterator))
                {
                    functionPhase = 0;
                    commandPhase = 1;
                    return true;
                }

                if (IsDescendantOf(function, forStatement.Iterator)
                    && IsDescendantOf(command, forStatement.Body))
                {
                    functionPhase = 1;
                    commandPhase = 0;
                    return true;
                }
            }

            return false;
        }

        private CommandAst GetFunctionScopeInvocation(FunctionDefinitionAst function, ScriptBlockAst functionScope)
        {
            CommandAst invocation = null;
            for (Ast parent = function.Parent; parent != null && parent != functionScope; parent = parent.Parent)
            {
                if (!(parent is ScriptBlockAst scope)
                    || !(scope.Parent is ScriptBlockExpressionAst scriptBlock))
                {
                    continue;
                }

                CommandAst command = GetScriptBlockCommand(scriptBlock);
                if (command != null
                    && (command.InvocationOperator == TokenKind.Ampersand
                        || command.InvocationOperator == TokenKind.Dot)
                    && command.CommandElements.Count > 0
                    && UnwrapParenthesizedExpression(command.CommandElements[0]) == scriptBlock)
                {
                    invocation = command;
                }
            }

            return invocation;
        }

        private bool IsImmediatelyInvokedChildScope(
            ScriptBlockAst commandScope,
            ScriptBlockAst functionScope,
            FunctionAnalysisContext functionAnalysis,
            out CommandAst invocation)
        {
            invocation = null;
            ScriptBlockAst currentScope = commandScope;
            while (currentScope != functionScope)
            {
                if (!(currentScope.Parent is ScriptBlockExpressionAst scriptBlock))
                {
                    return false;
                }

                CommandAst command = GetScriptBlockCommand(scriptBlock);
                bool directlyInvoked = command != null
                    && (command.InvocationOperator == TokenKind.Ampersand
                        || command.InvocationOperator == TokenKind.Dot)
                    && command.CommandElements.Count > 0
                    && UnwrapParenthesizedExpression(command.CommandElements[0]) == scriptBlock;
                if (!directlyInvoked
                    && !IsCallerScopedScriptBlock(currentScope, functionAnalysis)
                    && !IsSynchronousInvokeCommandScriptBlock(currentScope, functionAnalysis))
                {
                    return false;
                }

                ScriptBlockAst parentScope = null;
                for (Ast parent = currentScope.Parent; parent != null; parent = parent.Parent)
                {
                    if (parent is ScriptBlockAst scope)
                    {
                        parentScope = scope;
                        break;
                    }
                }

                if (parentScope == null)
                {
                    return false;
                }

                if (parentScope == functionScope)
                {
                    invocation = command;
                    return true;
                }

                currentScope = parentScope;
            }

            return false;
        }

        private int GetNamedBlockExecutionPhase(
            Ast ast,
            FunctionAnalysisContext functionAnalysis,
            out ScriptBlockAst containingExecutionBlock)
        {
            NamedBlockAst namedBlock = null;
            containingExecutionBlock = null;
            for (Ast current = ast; current != null; current = current.Parent)
            {
                if (current is NamedBlockAst block)
                {
                    namedBlock = block;
                }

                if (current != ast && current is FunctionDefinitionAst function)
                {
                    containingExecutionBlock = function.Body;
                    break;
                }

                if (current is ScriptBlockAst scriptBlock
                    && (scriptBlock.Parent == null
                        || IsDirectlyInvokedScriptBlock(scriptBlock)
                        || IsIsolatedRunspaceScriptBlock(scriptBlock, functionAnalysis)))
                {
                    containingExecutionBlock = scriptBlock;
                    break;
                }
            }

            if (namedBlock == null || containingExecutionBlock == null)
            {
                return -1;
            }

            switch (namedBlock.BlockKind)
            {
                case TokenKind.Dynamicparam:
                    return 0;
                case TokenKind.Begin:
                    return 1;
                case TokenKind.Process:
                    return 2;
                case TokenKind.End:
                    return 3;
                default:
                    return String.Equals(
                        namedBlock.BlockKind.ToString(),
                        "Clean",
                        StringComparison.OrdinalIgnoreCase) ? 4 : -1;
            }
        }

        private bool IsDirectlyInvokedScriptBlock(ScriptBlockAst scope)
        {
            if (IsInBackgroundPipeline(scope)
                || !(scope.Parent is ScriptBlockExpressionAst scriptBlock))
            {
                return false;
            }

            CommandAst command = GetScriptBlockCommand(scriptBlock);
            return command != null
                && (command.InvocationOperator == TokenKind.Ampersand
                    || command.InvocationOperator == TokenKind.Dot)
                && command.CommandElements.Count > 0
                && UnwrapParenthesizedExpression(command.CommandElements[0]) == scriptBlock;
        }

        private bool IsInBackgroundPipeline(Ast ast)
        {
#if CORECLR
            for (Ast current = ast; current != null; current = current.Parent)
            {
                if (current != ast && current is ScriptBlockAst)
                {
                    return false;
                }

                if (current is PipelineAst pipeline && pipeline.Background)
                {
                    return true;
                }
            }
#endif
            return false;
        }

        private bool TryGetNearestSharedForEachObjectExecutionPhase(
            Ast first,
            Ast second,
            out int firstPhase,
            out int secondPhase)
        {
            firstPhase = -1;
            secondPhase = -1;
            var firstCallbacks = new Dictionary<CommandAst, Tuple<int, int>>();
            foreach (Tuple<CommandAst, int, int> callback in GetForEachObjectExecutionPhases(first))
            {
                firstCallbacks[callback.Item1] = Tuple.Create(callback.Item2, callback.Item3);
            }

            List<Tuple<CommandAst, int, int>> secondCallbacks = GetForEachObjectExecutionPhases(second);
            int nearestDistance = Int32.MaxValue;
            foreach (Tuple<CommandAst, int, int> secondCallback in secondCallbacks)
            {
                if (firstCallbacks.TryGetValue(secondCallback.Item1, out Tuple<int, int> firstCallback))
                {
                    int distance = firstCallback.Item2 + secondCallback.Item3;
                    if (distance < nearestDistance)
                    {
                        firstPhase = firstCallback.Item1;
                        secondPhase = secondCallback.Item2;
                        nearestDistance = distance;
                    }
                }
            }

            return nearestDistance != Int32.MaxValue;
        }

        private List<Tuple<CommandAst, int, int>> GetForEachObjectExecutionPhases(Ast ast)
        {
            var callbacks = new List<Tuple<CommandAst, int, int>>();
            int depth = 0;
            for (Ast current = ast; current != null; current = current.Parent, depth++)
            {
                if (!(current is ScriptBlockAst scope)
                    || !(scope.Parent is ScriptBlockExpressionAst scriptBlock))
                {
                    continue;
                }

                CommandAst commandAst = GetScriptBlockCommand(scriptBlock);
                if (commandAst == null
                    || !IsForEachObjectCommand(GetCallbackCommandName(commandAst)))
                {
                    continue;
                }

                string parameterName = GetScriptBlockParameterName(commandAst, scriptBlock);
                List<ScriptBlockExpressionAst> callbackScriptBlocks = GetForEachObjectCallbackScriptBlocks(commandAst);
                bool inferPositionalPhases = callbackScriptBlocks.Count > 1
                    && !HasExplicitForEachObjectBeginOrEnd(commandAst);
                if (inferPositionalPhases && callbackScriptBlocks[0] == scriptBlock)
                {
                    parameterName = "Begin";
                }
                else if (inferPositionalPhases
                    && callbackScriptBlocks.Count > 2
                    && callbackScriptBlocks[callbackScriptBlocks.Count - 1] == scriptBlock)
                {
                    parameterName = "End";
                }

                if (IsParameter(parameterName, "Begin"))
                {
                    callbacks.Add(Tuple.Create(commandAst, 0, depth));
                }
                else if (IsParameter(parameterName, "Process"))
                {
                    callbacks.Add(Tuple.Create(commandAst, 1, depth));
                }
                else if (IsParameter(parameterName, "End"))
                {
                    callbacks.Add(Tuple.Create(commandAst, 3, depth));
                }
                else if (IsParameter(parameterName, "RemainingScripts"))
                {
                    callbacks.Add(Tuple.Create(commandAst, 2, depth));
                }
            }

            return callbacks;
        }

        private List<ScriptBlockExpressionAst> GetForEachObjectCallbackScriptBlocks(CommandAst commandAst)
        {
            return commandAst.FindAll(ast => ast is ScriptBlockExpressionAst, false)
                .OfType<ScriptBlockExpressionAst>()
                .Where(scriptBlock => IsForEachObjectCallbackScriptBlock(commandAst, scriptBlock))
                .OrderBy(scriptBlock => scriptBlock.Extent.StartOffset)
                .ToList();
        }

        private bool IsForEachObjectCallbackScriptBlock(
            CommandAst commandAst,
            ScriptBlockExpressionAst scriptBlock)
        {
            if (IsNestedInScriptBlock(scriptBlock, commandAst))
            {
                return false;
            }

            string parameterName = GetScriptBlockParameterName(commandAst, scriptBlock);
            return IsParameter(parameterName, "Process")
                || IsParameter(parameterName, "RemainingScripts");
        }

        private bool IsNestedInScriptBlock(Ast ast, Ast ancestor)
        {
            for (Ast current = ast.Parent; current != null && current != ancestor; current = current.Parent)
            {
                if (current is ScriptBlockAst)
                {
                    return true;
                }
            }

            return false;
        }

        private bool HasExplicitForEachObjectBeginOrEnd(CommandAst commandAst)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            Dictionary<string, ParameterMetadata> parameters = commandInfo == null
                ? null
                : GetCommandParameters(commandInfo);
            return parameters != null
                && commandAst.CommandElements
                    .OfType<CommandParameterAst>()
                    .Any(parameter =>
                    {
                        string parameterName = ResolveParameter(parameters, parameter.ParameterName)?.Name;
                        return IsParameter(parameterName, "Begin") || IsParameter(parameterName, "End");
                    });
        }

        private bool TryGetNearestSharedExecutionBlock(
            Ast first,
            Ast second,
            FunctionAnalysisContext functionAnalysis,
            out ScriptBlockAst executionBlock)
        {
            var firstBlocks = new Dictionary<ScriptBlockAst, int>();
            int depth = 0;
            for (Ast current = first; current != null; current = current.Parent, depth++)
            {
                if (current is ScriptBlockAst scope && IsExecutionBlock(scope, functionAnalysis))
                {
                    firstBlocks[scope] = depth;
                }
            }

            executionBlock = null;
            int nearestDistance = Int32.MaxValue;
            depth = 0;
            for (Ast current = second; current != null; current = current.Parent, depth++)
            {
                if (current is ScriptBlockAst scope
                    && firstBlocks.TryGetValue(scope, out int firstDepth)
                    && firstDepth + depth < nearestDistance)
                {
                    executionBlock = scope;
                    nearestDistance = firstDepth + depth;
                }
            }

            return executionBlock != null;
        }

        private bool IsExecutionBlock(ScriptBlockAst scope, FunctionAnalysisContext functionAnalysis)
        {
            return scope.Parent == null
                || scope.Parent is FunctionDefinitionAst
                || IsDirectlyInvokedScriptBlock(scope)
                || IsCallerScopedScriptBlock(scope, functionAnalysis)
                || IsSynchronousInvokeCommandScriptBlock(scope, functionAnalysis)
                || IsIsolatedRunspaceScriptBlock(scope, functionAnalysis);
        }

        private int GetNamedBlockExecutionPhase(Ast ast, ScriptBlockAst executionBlock)
        {
            for (Ast current = ast; current != null && current != executionBlock; current = current.Parent)
            {
                if (current is NamedBlockAst namedBlock && namedBlock.Parent == executionBlock)
                {
                    return GetNamedBlockExecutionPhase(namedBlock);
                }
            }

            return -1;
        }

        private int GetNamedBlockExecutionPhase(NamedBlockAst namedBlock)
        {
            switch (namedBlock.BlockKind)
            {
                case TokenKind.Dynamicparam:
                    return 0;
                case TokenKind.Begin:
                    return 1;
                case TokenKind.Process:
                    return 2;
                case TokenKind.End:
                    return 3;
                default:
                    return String.Equals(
                        namedBlock.BlockKind.ToString(),
                        "Clean",
                        StringComparison.OrdinalIgnoreCase) ? 4 : -1;
            }
        }

        private CommandAst GetCallerScopedCallbackCommand(Ast ast, FunctionAnalysisContext functionAnalysis)
        {
            for (Ast current = ast; current != null; current = current.Parent)
            {
                if (current is ScriptBlockAst scope
                    && scope.Parent is ScriptBlockExpressionAst scriptBlock)
                {
                    CommandAst command = GetScriptBlockCommand(scriptBlock);
                    if (command != null && IsCallerScopedScriptBlock(scope, functionAnalysis))
                    {
                        return command;
                    }
                }
            }

            return null;
        }

        private bool IsSynchronousInvokeCommandScriptBlock(
            ScriptBlockAst scope,
            FunctionAnalysisContext functionAnalysis)
        {
            if (!(scope.Parent is ScriptBlockExpressionAst scriptBlock)
                || !(GetScriptBlockCommand(scriptBlock) is CommandAst command))
            {
                return false;
            }

            return IsInvokeCommand(GetCallbackCommandName(command))
                && IsParameter(GetScriptBlockParameterName(command, scriptBlock), "ScriptBlock")
                && !IsScriptDefinedFunction(command, functionAnalysis)
                && !IsRemoteInvokeCommand(command);
        }

        private FunctionAnalysisContext GetFunctionNameIndex(Ast ast)
        {
            FunctionDefinitionAst[] functionDefinitions = ast.FindAll(
                candidate => candidate is FunctionDefinitionAst,
                true).OfType<FunctionDefinitionAst>().ToArray();

            var functionAnalysis = new FunctionAnalysisContext
            {
                FunctionNameIndex = new Dictionary<ScriptBlockAst, Dictionary<string, List<FunctionDefinitionAst>>>()
            };

            foreach (FunctionDefinitionAst function in functionDefinitions)
            {
                if (IsInConstantUnreachableBranch(function))
                {
                    continue;
                }

                ScriptBlockAst scope = GetNearestFunctionScope(function);
                if (scope != null)
                {
                    AddFunctionToIndex(functionAnalysis.FunctionNameIndex, scope, function);
                }
            }

            var previousScopes = new Dictionary<FunctionDefinitionAst, ScriptBlockAst>();
            foreach (FunctionDefinitionAst function in functionDefinitions)
            {
                if (!IsInConstantUnreachableBranch(function))
                {
                    previousScopes[function] = GetNearestFunctionScope(function);
                }
            }

            for (int iteration = 0; iteration <= previousScopes.Count; iteration++)
            {
                functionAnalysis.ClearCaches();
                var functionNameIndex = new Dictionary<ScriptBlockAst, Dictionary<string, List<FunctionDefinitionAst>>>();
                var currentScopes = new Dictionary<FunctionDefinitionAst, ScriptBlockAst>();
                foreach (FunctionDefinitionAst function in previousScopes.Keys)
                {
                    ScriptBlockAst scope = GetFunctionScope(function, functionAnalysis);
                    currentScopes[function] = scope;
                    if (scope != null)
                    {
                        AddFunctionToIndex(functionNameIndex, scope, function);
                        ScriptBlockAst initializationScope = GetJobInitializationScope(function, functionAnalysis, scope);
                        if (initializationScope != null)
                        {
                            AddFunctionToIndex(functionNameIndex, initializationScope, function);
                        }
                    }
                }

                bool scopesChanged = previousScopes.Any(pair => currentScopes[pair.Key] != pair.Value);
                functionAnalysis.FunctionNameIndex = functionNameIndex;
                previousScopes = currentScopes;
                if (!scopesChanged)
                {
                    break;
                }
            }

            functionAnalysis.ClearCaches();
            return functionAnalysis;
        }

        private void AddFunctionToIndex(
            Dictionary<ScriptBlockAst, Dictionary<string, List<FunctionDefinitionAst>>> functionNameIndex,
            ScriptBlockAst scope,
            FunctionDefinitionAst function)
        {
            string functionName = Helper.Instance.FunctionNameWithoutScope(function.Name);
            if (String.IsNullOrEmpty(functionName))
            {
                return;
            }

            if (!functionNameIndex.TryGetValue(
                scope,
                out Dictionary<string, List<FunctionDefinitionAst>> functionNames))
            {
                functionNames = new Dictionary<string, List<FunctionDefinitionAst>>(StringComparer.OrdinalIgnoreCase);
                functionNameIndex.Add(scope, functionNames);
            }

            if (functionNames.TryGetValue(functionName, out List<FunctionDefinitionAst> functionDefinitions))
            {
                functionDefinitions.Add(function);
            }
            else
            {
                functionNames.Add(functionName, new List<FunctionDefinitionAst> { function });
            }
        }

        private ScriptBlockAst GetNearestFunctionScope(FunctionDefinitionAst function)
        {
            for (Ast parent = function.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst scope)
                {
                    return scope;
                }
            }

            return null;
        }

        private ScriptBlockAst GetFunctionScope(
            FunctionDefinitionAst function,
            FunctionAnalysisContext functionAnalysis)
        {
            if (function.Name.StartsWith("script:", StringComparison.OrdinalIgnoreCase)
                || function.Name.StartsWith("global:", StringComparison.OrdinalIgnoreCase))
            {
                ScriptBlockAst scope = GetNearestFunctionScope(function);
                ScriptBlockAst parentScope;
                while (scope != null && TryGetInvokedParentScope(scope, functionAnalysis, out parentScope))
                {
                    scope = parentScope;
                }

                if (scope != null && scope != GetNearestFunctionScope(function))
                {
                    if (GetJobScriptBlockScope(scope, functionAnalysis) is ScriptBlockAst jobScriptBlock)
                    {
                        return jobScriptBlock;
                    }

                    return scope;
                }
            }

            for (Ast parent = function.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst scope
                    && GetJobScriptBlockScope(scope, functionAnalysis) is ScriptBlockAst jobScriptBlock)
                {
                    return jobScriptBlock;
                }

                if (parent is ScriptBlockAst functionScope
                    && !IsCallerScopedScriptBlock(functionScope, functionAnalysis))
                {
                    return functionScope;
                }
            }

            return null;
        }

        private bool TryGetInvokedParentScope(
            ScriptBlockAst scope,
            FunctionAnalysisContext functionAnalysis,
            out ScriptBlockAst parentScope)
        {
            parentScope = null;
            if (IsInBackgroundPipeline(scope))
            {
                return false;
            }

            if (!(scope.Parent is ScriptBlockExpressionAst scriptBlock))
            {
                return false;
            }

            CommandAst command = GetScriptBlockCommand(scriptBlock);
            bool directlyInvoked = command != null
                && (command.InvocationOperator == TokenKind.Ampersand
                    || command.InvocationOperator == TokenKind.Dot)
                && command.CommandElements.Count > 0
                && UnwrapParenthesizedExpression(command.CommandElements[0]) == scriptBlock;
            if (!directlyInvoked
                && !IsCallerScopedScriptBlock(scope, functionAnalysis)
                && !IsSynchronousInvokeCommandScriptBlock(scope, functionAnalysis))
            {
                return false;
            }

            for (Ast parent = scope.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst enclosingScope)
                {
                    parentScope = enclosingScope;
                    return true;
                }
            }

            return false;
        }

        private ScriptBlockAst GetJobScriptBlockScope(
            ScriptBlockAst scope,
            FunctionAnalysisContext functionAnalysis)
        {
            if (!(scope.Parent is ScriptBlockExpressionAst scriptBlock)
                || !(GetScriptBlockCommand(scriptBlock) is CommandAst commandAst)
                || !IsJobCommand(GetCallbackCommandName(commandAst))
                || IsScriptDefinedFunction(commandAst, functionAnalysis)
                || !IsParameter(
                    GetScriptBlockParameterName(commandAst, scriptBlock),
                    "InitializationScript"))
            {
                return null;
            }

            return commandAst.FindAll(ast => ast is ScriptBlockExpressionAst, true)
                .OfType<ScriptBlockExpressionAst>()
                .Where(candidate => candidate != scriptBlock
                    && IsParameter(
                        GetScriptBlockParameterName(commandAst, candidate),
                        "ScriptBlock"))
                .Select(candidate => candidate.ScriptBlock)
                .FirstOrDefault();
        }

        private ScriptBlockAst GetJobInitializationScope(
            FunctionDefinitionAst function,
            FunctionAnalysisContext functionAnalysis,
            ScriptBlockAst jobScriptBlock)
        {
            if (jobScriptBlock == null)
            {
                return null;
            }

            for (Ast parent = function.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is ScriptBlockAst scope
                    && GetJobScriptBlockScope(scope, functionAnalysis) == jobScriptBlock)
                {
                    return scope;
                }
            }

            return null;
        }

        private bool IsCallerScopedScriptBlock(
        ScriptBlockAst scope,
        FunctionAnalysisContext functionAnalysis)
        {
        if (functionAnalysis.CallerScopedScriptBlockCache.TryGetValue(scope, out bool? cachedResult))
        {
            return cachedResult.GetValueOrDefault();
        }

        functionAnalysis.CallerScopedScriptBlockCache[scope] = null;
        bool result = false;
        if (IsInBackgroundPipeline(scope)
            || !(scope.Parent is ScriptBlockExpressionAst scriptBlock))
        {
            functionAnalysis.CallerScopedScriptBlockCache[scope] = result;
            return result;
        }

        CommandAst commandAst = GetScriptBlockCommand(scriptBlock);
        if (commandAst == null || IsScriptDefinedFunction(commandAst, functionAnalysis))
        {
            functionAnalysis.CallerScopedScriptBlockCache[scope] = result;
            return result;
        }

        if (commandAst.InvocationOperator == TokenKind.Dot
            && commandAst.CommandElements.Count > 0
            && UnwrapParenthesizedExpression(commandAst.CommandElements[0]) == scriptBlock)
        {
            result = true;
        }
        else
        {
            string commandName = GetCallbackCommandName(commandAst);
            if (IsForEachObjectCommand(commandName))
            {
                if (HasCommandParameter(commandAst, "MemberName")
                    || HasPositionalCommandParameter(commandAst, scriptBlock, "MemberName"))
                {
                    functionAnalysis.CallerScopedScriptBlockCache[scope] = result;
                    return result;
                }

                string parameterName = GetScriptBlockParameterName(commandAst, scriptBlock);
                result = !IsParameter(parameterName, "Parallel")
                    && (IsParameter(parameterName, "Begin")
                        || IsParameter(parameterName, "Process")
                        || IsParameter(parameterName, "End")
                        || IsParameter(parameterName, "RemainingScripts"));
            }
            else if (IsWhereObjectCommand(commandName))
            {
                result = IsParameter(GetScriptBlockParameterName(commandAst, scriptBlock), "FilterScript");
            }
            else if (IsInvokeCommand(commandName)
                && IsParameter(GetScriptBlockParameterName(commandAst, scriptBlock), "ScriptBlock"))
            {
                result = HasEnabledCommandParameter(commandAst, "NoNewScope")
                    && !IsRemoteInvokeCommand(commandAst);
            }
            }

        functionAnalysis.CallerScopedScriptBlockCache[scope] = result;
        return result;
        }

        private Ast UnwrapParenthesizedExpression(Ast ast)
        {
            while (true)
            {
                if (ast is ConvertExpressionAst conversion
                    && conversion.StaticType == typeof(ScriptBlock))
                {
                    ast = conversion.Child;
                    continue;
                }

                PipelineAst pipeline;
                if (ast is ParenExpressionAst parenthesizedExpression
                    && parenthesizedExpression.Pipeline is PipelineAst parenthesizedPipeline)
                {
                    pipeline = parenthesizedPipeline;
                }
                else if (ast is SubExpressionAst subExpression
                    && subExpression.SubExpression.Statements.Count == 1
                    && subExpression.SubExpression.Statements[0] is PipelineAst subExpressionPipeline)
                {
                    pipeline = subExpressionPipeline;
                }
                else
                {
                    break;
                }

                if (pipeline == null
                    || pipeline.PipelineElements.Count != 1
                    || !(pipeline.PipelineElements[0] is CommandExpressionAst commandExpression))
                {
                    break;
                }

                ast = commandExpression.Expression;
            }

            return ast;
        }

        private bool IsIsolatedRunspaceScriptBlock(
        ScriptBlockAst scope,
        FunctionAnalysisContext functionAnalysis)
        {
        if (functionAnalysis.IsolatedRunspaceScriptBlockCache.TryGetValue(scope, out bool? cachedResult))
        {
            return cachedResult.GetValueOrDefault();
        }

        functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = null;
        bool result = false;
        if (IsInBackgroundPipeline(scope))
        {
            functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = true;
            return true;
        }

        if (IsNativeDscScriptPropertyValue(scope))
        {
            functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = true;
            return true;
        }

        if (!(scope.Parent is ScriptBlockExpressionAst scriptBlock))
        {
            functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = result;
            return result;
        }

        CommandAst commandAst = GetScriptBlockCommand(scriptBlock);
        bool isDscScriptProperty = false;
        if (commandAst == null)
        {
            commandAst = GetPrecedingDscScriptPropertyCommand(scriptBlock, functionAnalysis);
            isDscScriptProperty = commandAst != null;
        }
        else
        {
            isDscScriptProperty = IsDscScriptPropertyCommand(commandAst, functionAnalysis);
        }

        if (commandAst == null
            || (!isDscScriptProperty && IsScriptDefinedFunction(commandAst, functionAnalysis)))
        {
            functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = result;
            return result;
        }

        string commandName = GetCallbackCommandName(commandAst);
        string parameterName = GetScriptBlockParameterName(commandAst, scriptBlock);
        if (IsForEachObjectCommand(commandName) && IsParameter(parameterName, "Parallel"))
        {
            result = true;
        }
        else if (IsJobCommand(commandName)
            && (IsParameter(parameterName, "ScriptBlock")
                || IsParameter(parameterName, "InitializationScript")))
        {
            result = true;
        }
        else if (String.Equals(commandName, "Invoke-Command", StringComparison.OrdinalIgnoreCase)
            && IsParameter(parameterName, "ScriptBlock")
            && IsRemoteInvokeCommand(commandAst))
        {
            result = true;
        }
        else if (String.Equals(commandName, "InlineScript", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
        }
        else
        {
            result = isDscScriptProperty;
        }

        functionAnalysis.IsolatedRunspaceScriptBlockCache[scope] = result;
        return result;
        }

        private bool IsNativeDscScriptPropertyValue(ScriptBlockAst scope)
        {
            for (Ast current = scope; current != null; current = current.Parent)
            {
                if (current != scope && current is ScriptBlockAst)
                {
                    return false;
                }

                if (!(current is HashtableAst hashtable)
                    || !hashtable.KeyValuePairs.Any(pair =>
                        pair.Item1 is StringConstantExpressionAst propertyName
                        && IsDscScriptPropertyName(propertyName.Value)
                        && IsDescendantOf(scope, pair.Item2)))
                {
                    continue;
                }

                for (Ast parent = hashtable.Parent; parent != null; parent = parent.Parent)
                {
                    if (parent is ScriptBlockAst)
                    {
                        break;
                    }

                    if (parent is DynamicKeywordStatementAst dynamicKeyword
                        && dynamicKeyword.CommandElements.Count > 0
                        && String.Equals(
                            dynamicKeyword.CommandElements[0].ToString(),
                            "Script",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool IsDscScriptPropertyName(string propertyName)
        {
            return String.Equals(propertyName, "GetScript", StringComparison.OrdinalIgnoreCase)
                || String.Equals(propertyName, "TestScript", StringComparison.OrdinalIgnoreCase)
                || String.Equals(propertyName, "SetScript", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsDscScriptPropertyCommand(
            CommandAst commandAst,
            FunctionAnalysisContext functionAnalysis)
        {
            if (commandAst.CommandElements.Count < 2
                || !String.Equals(commandAst.CommandElements[1].ToString(), "=", StringComparison.Ordinal))
            {
                return false;
            }

            string propertyName = commandAst.GetCommandName();
            if (!String.Equals(propertyName, "GetScript", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(propertyName, "TestScript", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(propertyName, "SetScript", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            for (Ast parent = commandAst.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is CommandAst resource
                    && String.Equals(resource.GetCommandName(), "Script", StringComparison.OrdinalIgnoreCase)
                    && IsDscScriptPropertyInResourceBody(commandAst, resource, functionAnalysis))
                {
                    return true;
                }

                if (parent is CommandExpressionAst bodyExpression
                    && bodyExpression.Expression is ScriptBlockExpressionAst body)
                {
                    CommandAst followingLineResource = GetFollowingLineDscResourceDeclaration(body, functionAnalysis);
                    if (followingLineResource != null
                        && String.Equals(followingLineResource.GetCommandName(), "Script", StringComparison.OrdinalIgnoreCase))
                    {
                        return IsDscScriptPropertyInResourceBody(commandAst, followingLineResource, functionAnalysis);
                    }
                }
            }

            return false;
        }

        private bool IsDscScriptPropertyInResourceBody(
            CommandAst propertyCommand,
            CommandAst resource,
            FunctionAnalysisContext functionAnalysis)
        {
            ScriptBlockExpressionAst body = GetDscResourceBody(resource);
            if (body == null || !IsDscResourceCommand(resource, functionAnalysis))
            {
                return false;
            }

            for (Ast parent = propertyCommand.Parent; parent != null; parent = parent.Parent)
            {
                if (parent == body.ScriptBlock)
                {
                    return true;
                }

                if (parent is ScriptBlockAst)
                {
                    return false;
                }
            }

            return false;
        }

        private bool IsJobCommand(string commandName)
        {
            return String.Equals(commandName, "Start-Job", StringComparison.OrdinalIgnoreCase)
                || String.Equals(commandName, "Start-ThreadJob", StringComparison.OrdinalIgnoreCase);
        }

        private CommandAst GetPrecedingDscScriptPropertyCommand(
            ScriptBlockExpressionAst scriptBlock,
            FunctionAnalysisContext functionAnalysis)
        {
        if (!(scriptBlock.Parent is CommandExpressionAst commandExpression)
            || !(commandExpression.Parent is PipelineAst pipeline))
        {
            return null;
        }

        Ast statement = pipeline;
        for (Ast parent = pipeline.Parent; parent != null; parent = parent.Parent)
        {
            var statements = (parent as NamedBlockAst)?.Statements
                ?? (parent as StatementBlockAst)?.Statements;
            if (statements == null)
            {
                statement = parent;
                continue;
            }

            int index = statements.IndexOf(statement as StatementAst);
            if (index <= 0
                || !(statements[index - 1] is PipelineAst propertyPipeline)
                || propertyPipeline.PipelineElements.Count != 1
                || !(propertyPipeline.PipelineElements[0] is CommandAst propertyCommand)
                || propertyCommand.CommandElements.Count != 2
                || !String.Equals(propertyCommand.CommandElements[1].ToString(), "=", StringComparison.Ordinal))
            {
                return null;
            }

            return IsDscScriptPropertyCommand(propertyCommand, functionAnalysis) ? propertyCommand : null;
        }

        return null;
        }

        private CommandAst GetScriptBlockCommand(ScriptBlockExpressionAst scriptBlock)
        {
            Ast current = scriptBlock;
            while (current.Parent != null)
            {
                if (current.Parent is CommandAst commandAst)
                {
                    return commandAst;
                }

                if (current.Parent is ArrayLiteralAst arrayLiteral)
                {
                    current = arrayLiteral;
                    continue;
                }

                if (current.Parent is ArrayExpressionAst arrayExpression)
                {
                    current = arrayExpression;
                    continue;
                }

                if (current.Parent is ConvertExpressionAst convertExpression
                    && convertExpression.Child == current)
                {
                    if (convertExpression.StaticType == typeof(void))
                    {
                        return null;
                    }

                    current = convertExpression;
                    continue;
                }

                if (current.Parent is PipelineAst pipeline)
                {
                    if (!IsValuePreservingExpressionPipeline(pipeline))
                    {
                        return null;
                    }

                    current = pipeline;
                    continue;
                }

                if (current.Parent is ParenExpressionAst
                    || current.Parent is SubExpressionAst
                    || current.Parent is CommandExpressionAst
                    || current.Parent is StatementBlockAst)
                {
                    current = current.Parent;
                    continue;
                }

                if (current.Parent is CommandParameterAst parameter
                    && parameter.Argument == current)
                {
                    current = parameter;
                    continue;
                }

                return null;
            }

            return null;
        }

        private bool IsValuePreservingExpressionPipeline(PipelineAst pipeline)
        {
#if CORECLR
            if (pipeline.Background)
            {
                return false;
            }
#endif

            return pipeline.PipelineElements.Count == 1
                && pipeline.PipelineElements[0] is CommandExpressionAst commandExpression
                && commandExpression.Redirections.Count == 0;
        }

        private string GetCallbackCommandName(CommandAst commandAst)
        {
            string commandName = commandAst.GetCommandName();
            if (commandName == null)
            {
                return null;
            }

            const string coreModulePrefix = "Microsoft.PowerShell.Core\\";
            if (commandName.StartsWith(coreModulePrefix, StringComparison.OrdinalIgnoreCase))
            {
                commandName = commandName.Substring(coreModulePrefix.Length);
            }
            else if (commandName.EndsWith("\\Start-ThreadJob", StringComparison.OrdinalIgnoreCase))
            {
                commandName = "Start-ThreadJob";
            }
            else if (commandName.IndexOf('\\') >= 0)
            {
                return null;
            }

            string cmdletName = Helper.Instance.GetCmdletNameFromAlias(commandName);
            return String.IsNullOrEmpty(cmdletName) ? commandName : cmdletName;
        }

        private string GetScriptBlockParameterName(
            CommandAst commandAst,
            ScriptBlockExpressionAst scriptBlock)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            if (commandInfo == null)
            {
                return null;
            }

            Dictionary<string, ParameterMetadata> parameters = GetCommandParameters(commandInfo);

            CommandParameterAst attachedParameter = commandAst.CommandElements
                .OfType<CommandParameterAst>()
                .FirstOrDefault(parameter => parameter.Argument != null
                    && (parameter.Argument == scriptBlock
                        || IsDescendantOf(scriptBlock, parameter.Argument)));
            if (parameters == null)
            {
                return IsInvokeCommand(GetCallbackCommandName(commandAst))
                    && attachedParameter != null
                    && IsInvokeCommandScriptBlockParameter(attachedParameter.ParameterName)
                        ? "ScriptBlock"
                        : null;
            }

            if (attachedParameter != null)
            {
                return ResolveParameter(parameters, attachedParameter.ParameterName)?.Name;
            }

            if (IsWhereObjectCommand(GetCallbackCommandName(commandAst))
                && commandAst.CommandElements
                    .OfType<CommandParameterAst>()
                    .Any(parameter => IsParameter(
                        ResolveParameter(parameters, parameter.ParameterName)?.Name,
                        "Property")))
            {
                return null;
            }

            CommandElementAst argumentElement = commandAst.CommandElements
                .FirstOrDefault(element => element == scriptBlock
                    || IsDescendantOf(scriptBlock, element));
            int scriptBlockIndex = argumentElement == null
                ? -1
                : commandAst.CommandElements.IndexOf(argumentElement);
            if (scriptBlockIndex < 0)
            {
                return null;
            }

            int positionalIndex = 0;
            for (int i = 1; i <= scriptBlockIndex; i++)
            {
                CommandElementAst commandElement = commandAst.CommandElements[i];
                if (i == scriptBlockIndex)
                {
                    return GetPositionalScriptBlockParameter(parameters, positionalIndex)?.Name;
                }

                if (!(commandElement is CommandParameterAst parameter))
                {
                    positionalIndex++;
                    continue;
                }

                ParameterMetadata parameterMetadata = ResolveParameter(parameters, parameter.ParameterName);
                if (parameter.Argument != null
                    || parameterMetadata?.ParameterType == typeof(SwitchParameter))
                {
                    continue;
                }

                if (i + 1 == scriptBlockIndex)
                {
                    return parameterMetadata?.Name;
                }

                if (i + 1 < scriptBlockIndex
                    && !(commandAst.CommandElements[i + 1] is CommandParameterAst))
                {
                    i++;
                }
            }

            return null;
        }

        private bool HasPositionalCommandParameter(
            CommandAst commandAst,
            ScriptBlockExpressionAst scriptBlock,
            string parameterName)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            Dictionary<string, ParameterMetadata> parameters = commandInfo == null
                ? null
                : GetCommandParameters(commandInfo);
            if (parameters == null)
            {
                return false;
            }

            CommandElementAst argumentElement = commandAst.CommandElements
                .FirstOrDefault(element => element == scriptBlock
                    || IsDescendantOf(scriptBlock, element));
            int scriptBlockIndex = argumentElement == null
                ? -1
                : commandAst.CommandElements.IndexOf(argumentElement);
            if (scriptBlockIndex < 0)
            {
                return false;
            }

            int positionalIndex = 0;
            for (int i = 1; i < scriptBlockIndex; i++)
            {
                CommandElementAst commandElement = commandAst.CommandElements[i];
                if (!(commandElement is CommandParameterAst parameter))
                {
                    if (IsPositionalParameter(parameters, positionalIndex, parameterName, commandElement))
                    {
                        return true;
                    }

                    positionalIndex++;
                    continue;
                }

                ParameterMetadata metadata = ResolveParameter(parameters, parameter.ParameterName);
                if (parameter.Argument != null || metadata?.ParameterType == typeof(SwitchParameter))
                {
                    continue;
                }

                if (i + 1 < scriptBlockIndex
                    && !(commandAst.CommandElements[i + 1] is CommandParameterAst))
                {
                    i++;
                }
            }

            return false;
        }

        private bool IsPositionalParameter(
            Dictionary<string, ParameterMetadata> parameters,
            int position,
            string parameterName,
            Ast argument)
        {
            ParameterMetadata targetParameter = parameters.Values.FirstOrDefault(parameter =>
                String.Equals(parameter.Name, parameterName, StringComparison.OrdinalIgnoreCase));
            if (targetParameter == null)
            {
                return false;
            }

            Type argumentType = (argument as ExpressionAst)?.StaticType;
            if (argumentType == null)
            {
                return false;
            }

            IEnumerable<ParameterAttribute> targetAttributes = targetParameter.Attributes
                .OfType<ParameterAttribute>()
                .Where(attribute => attribute.Position == position);
            foreach (ParameterMetadata parameter in parameters.Values)
            {
                Type parameterType = parameter.ParameterType.IsArray
                    ? parameter.ParameterType.GetElementType()
                    : parameter.ParameterType;
                if (!parameterType.IsAssignableFrom(argumentType))
                {
                    continue;
                }

                IEnumerable<string> parameterSets = parameter.Attributes
                    .OfType<ParameterAttribute>()
                    .Where(attribute => attribute.Position == position)
                    .Select(attribute => attribute.ParameterSetName);
                if (targetAttributes.Select(attribute => attribute.ParameterSetName)
                    .Any(targetSet => parameterSets.Any(parameterSet =>
                        String.IsNullOrEmpty(targetSet)
                        || String.IsNullOrEmpty(parameterSet)
                        || targetSet == "__AllParameterSets"
                        || parameterSet == "__AllParameterSets"
                        || String.Equals(targetSet, parameterSet, StringComparison.OrdinalIgnoreCase))))
                {
                    return true;
                }
            }

            return false;
        }

        private ParameterMetadata ResolveParameter(
            Dictionary<string, ParameterMetadata> parameters,
            string parameterName)
        {
            if (String.IsNullOrEmpty(parameterName))
            {
                return null;
            }

            ParameterMetadata exactMatch = null;
            var prefixMatches = new List<ParameterMetadata>();
            foreach (ParameterMetadata parameter in parameters.Values)
            {
                if (String.Equals(parameter.Name, parameterName, StringComparison.OrdinalIgnoreCase)
                    || parameter.Aliases.Contains(parameterName, StringComparer.OrdinalIgnoreCase))
                {
                    exactMatch = parameter;
                    break;
                }

                if (parameter.Name.StartsWith(parameterName, StringComparison.OrdinalIgnoreCase)
                    || parameter.Aliases.Any(alias => alias.StartsWith(parameterName, StringComparison.OrdinalIgnoreCase)))
                {
                    prefixMatches.Add(parameter);
                }
            }

            return exactMatch ?? (prefixMatches.Count == 1 ? prefixMatches[0] : null);
        }

        private ParameterMetadata GetPositionalScriptBlockParameter(
            Dictionary<string, ParameterMetadata> parameters,
            int position)
        {
            ParameterMetadata match = null;
            ParameterMetadata remainingScriptsParameter = null;
            foreach (ParameterMetadata parameter in parameters.Values)
            {
                Type parameterType = parameter.ParameterType;
                if (parameterType.IsArray)
                {
                    parameterType = parameterType.GetElementType();
                }

                if (!typeof(ScriptBlock).IsAssignableFrom(parameterType))
                {
                    continue;
                }

                IEnumerable<ParameterAttribute> parameterAttributes = parameter.Attributes.OfType<ParameterAttribute>();
                if (parameterAttributes.Any(attribute => attribute.Position == position))
                {
                    if (match != null)
                    {
                        return null;
                    }

                    match = parameter;
                }

                if (parameterAttributes.Any(attribute => attribute.ValueFromRemainingArguments))
                {
                    if (remainingScriptsParameter != null)
                    {
                        return null;
                    }

                    remainingScriptsParameter = parameter;
                }
            }

            return match ?? remainingScriptsParameter;
        }

        private bool HasCommandParameter(CommandAst commandAst, string parameterName)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            if (commandInfo == null)
            {
                return false;
            }

            Dictionary<string, ParameterMetadata> parameters = GetCommandParameters(commandInfo);
            return commandAst.CommandElements
                .OfType<CommandParameterAst>()
                .Any(parameter =>
                {
                    string resolvedName = parameters == null
                        ? null
                        : ResolveParameter(parameters, parameter.ParameterName)?.Name;
                    return resolvedName?.Equals(parameterName, StringComparison.OrdinalIgnoreCase) == true
                        || (resolvedName == null
                            && IsInvokeCommand(GetCallbackCommandName(commandAst))
                            && IsInvokeCommandParameter(parameter.ParameterName, parameterName));
                });
        }

        private bool HasEnabledCommandParameter(CommandAst commandAst, string parameterName)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            Dictionary<string, ParameterMetadata> parameters = commandInfo == null
                ? null
                : GetCommandParameters(commandInfo);
            foreach (CommandParameterAst parameter in commandAst.CommandElements.OfType<CommandParameterAst>())
            {
                string resolvedName = parameters == null
                    ? null
                    : ResolveParameter(parameters, parameter.ParameterName)?.Name;
                if (!String.Equals(resolvedName, parameterName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (parameter.Argument == null)
                {
                    return true;
                }

                try
                {
                    return LanguagePrimitives.IsTrue(parameter.Argument.SafeGetValue());
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsRemoteInvokeCommand(CommandAst commandAst)
        {
            CommandInfo commandInfo = Helper.Instance.GetCommandInfo(GetCallbackCommandName(commandAst));
            if (commandInfo == null)
            {
                return false;
            }

            Dictionary<string, ParameterMetadata> parameters = GetCommandParameters(commandInfo);
            if (parameters == null)
            {
                return false;
            }

            string[] remoteTargetParameters =
            {
                "ComputerName",
                "Session",
                "ConnectionUri",
                "HostName",
                "VMId",
                "VMName",
                "ContainerId",
                "SSHConnection"
            };

            foreach (CommandParameterAst parameter in commandAst.CommandElements.OfType<CommandParameterAst>())
            {
                string parameterName = ResolveParameter(parameters, parameter.ParameterName)?.Name;
                if (remoteTargetParameters.Contains(parameterName, StringComparer.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            int positionalIndex = 0;
            for (int i = 1; i < commandAst.CommandElements.Count; i++)
            {
                CommandElementAst element = commandAst.CommandElements[i];
                if (element is CommandParameterAst parameter)
                {
                    ParameterMetadata metadata = ResolveParameter(parameters, parameter.ParameterName);
                    if (parameter.Argument == null
                        && metadata?.ParameterType != typeof(SwitchParameter)
                        && (i + 1 < commandAst.CommandElements.Count
                            && !(commandAst.CommandElements[i + 1] is CommandParameterAst)))
                    {
                        i++;
                    }

                    continue;
                }

                bool isScriptBlock = UnwrapParenthesizedExpression(element) is ScriptBlockExpressionAst;
                if (!isScriptBlock
                    && remoteTargetParameters.Any(name =>
                        parameters.TryGetValue(name, out ParameterMetadata metadata)
                        && metadata.Attributes.OfType<ParameterAttribute>()
                            .Any(attribute => attribute.Position == positionalIndex)))
                {
                    return true;
                }

                positionalIndex++;
            }

            return false;
        }

        private Dictionary<string, ParameterMetadata> GetCommandParameters(CommandInfo commandInfo)
        {
            if ((commandInfo.CommandType & CommandTypes.Application) != 0)
            {
                return null;
            }

            try
            {
                return commandInfo.Parameters;
            }
            catch (InvalidOperationException)
            {
                return GetCommandParametersWithoutCache(commandInfo);
            }
            catch (NotSupportedException)
            {
                return GetCommandParametersWithoutCache(commandInfo);
            }
        }

        private Dictionary<string, ParameterMetadata> GetCommandParametersWithoutCache(CommandInfo commandInfo)
        {
            try
            {
                return Helper.Instance.GetCommandInfo(commandInfo.Name, bypassCache: true)?.Parameters;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        private bool IsInvokeCommand(string commandName)
        {
            return String.Equals(commandName, "Invoke-Command", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsInvokeCommandScriptBlockParameter(string parameterName)
        {
            return String.Equals(parameterName, "ScriptBlock", StringComparison.OrdinalIgnoreCase)
                || String.Equals(parameterName, "Command", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsInvokeCommandParameter(string parameterName, string expectedName)
        {
            if (String.Equals(expectedName, "ScriptBlock", StringComparison.OrdinalIgnoreCase))
            {
                return IsInvokeCommandScriptBlockParameter(parameterName);
            }

            if (String.Equals(expectedName, "ComputerName", StringComparison.OrdinalIgnoreCase))
            {
                return String.Equals(parameterName, "ComputerName", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(parameterName, "Cn", StringComparison.OrdinalIgnoreCase);
            }

            if (String.Equals(expectedName, "Session", StringComparison.OrdinalIgnoreCase))
            {
                return String.Equals(parameterName, "Session", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(parameterName, "PSSession", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private bool IsParameter(string parameter, string parameterName)
        {
            return String.Equals(parameter, parameterName, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsForEachObjectCommand(string commandName)
        {
            return String.Equals(commandName, "ForEach-Object", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsWhereObjectCommand(string commandName)
        {
            return String.Equals(commandName, "Where-Object", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsInConstantUnreachableBranch(FunctionDefinitionAst function)
        {
            for (Ast parent = function.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is WhileStatementAst whileStatement
                    && IsDescendantOf(function, whileStatement.Body)
                    && IsConstantFalseCondition(whileStatement.Condition))
                {
                    return true;
                }

                if (parent is ForStatementAst forStatement
                    && (IsDescendantOf(function, forStatement.Body)
                        || (forStatement.Iterator != null
                            && IsDescendantOf(function, forStatement.Iterator)))
                    && forStatement.Condition != null
                    && IsConstantFalseCondition(forStatement.Condition))
                {
                    return true;
                }

                if (!(parent is IfStatementAst ifStatement))
                {
                    continue;
                }

                int containingClauseIndex = -1;
                for (int i = 0; i < ifStatement.Clauses.Count; i++)
                {
                    Tuple<PipelineBaseAst, StatementBlockAst> clause = ifStatement.Clauses[i];
                    bool inCondition = IsDescendantOf(function, clause.Item1);
                    bool inBody = IsDescendantOf(function, clause.Item2);
                    if (inCondition || inBody)
                    {
                        if (inBody && IsConstantFalseCondition(clause.Item1))
                        {
                            return true;
                        }

                        containingClauseIndex = i;
                        break;
                    }
                }

                if (containingClauseIndex >= 0
                    && ifStatement.Clauses.Take(containingClauseIndex)
                        .Any(clause => IsConstantTrueCondition(clause.Item1)))
                {
                    return true;
                }

                if (ifStatement.ElseClause != null
                    && IsDescendantOf(function, ifStatement.ElseClause)
                    && ifStatement.Clauses.Any(clause => IsConstantTrueCondition(clause.Item1)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsDescendantOf(Ast ast, Ast ancestor)
        {
            for (Ast parent = ast.Parent; parent != null; parent = parent.Parent)
            {
                if (parent == ancestor)
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsConstantFalseCondition(PipelineBaseAst condition)
        {
            ExpressionAst expression = condition.GetPureExpression();
            if (expression == null)
            {
                return false;
            }

            try
            {
                return !LanguagePrimitives.IsTrue(expression.SafeGetValue());
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private bool IsConstantTrueCondition(PipelineBaseAst condition)
        {
            ExpressionAst expression = condition.GetPureExpression();
            if (expression == null)
            {
                return false;
            }

            try
            {
                return LanguagePrimitives.IsTrue(expression.SafeGetValue());
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private ScriptBlockExpressionAst GetDscResourceBody(CommandAst cmdAst)
        {
            if (cmdAst.InvocationOperator != TokenKind.Unknown
                || cmdAst.CommandElements.Count < 2
                || !(cmdAst.CommandElements[1] is ExpressionAst)
                || cmdAst.CommandElements[1].Extent.Text == "="
                || cmdAst.Redirections.Count != 0)
            {
                return null;
            }

            if (!(cmdAst.Parent is PipelineAst commandPipeline)
                || commandPipeline.PipelineElements.Count != 1
                || commandPipeline.PipelineElements[0] != cmdAst
#if CORECLR
                || commandPipeline.Background
#endif
                || !(commandPipeline.Parent is NamedBlockAst || commandPipeline.Parent is StatementBlockAst))
            {
                return null;
            }

            if (cmdAst.CommandElements.Count == 3)
            {
                return cmdAst.CommandElements[2] as ScriptBlockExpressionAst;
            }

            // A resource's opening brace can be on the following line.
            if (cmdAst.CommandElements.Count == 2 && cmdAst.Parent is PipelineAst pipeline)
            {
                Ast statement = pipeline;
                for (Ast parent = pipeline.Parent; parent != null; parent = parent.Parent)
                {
                    var statements = (parent as NamedBlockAst)?.Statements
                        ?? (parent as StatementBlockAst)?.Statements;
                    if (statements == null)
                    {
                        statement = parent;
                        continue;
                    }

                    int index = statements.IndexOf(statement as StatementAst);
                    if (index >= 0 && index + 1 < statements.Count
                        && statements[index + 1] is PipelineAst bodyPipeline
                        && bodyPipeline.PipelineElements.Count == 1
#if CORECLR
                        && !bodyPipeline.Background
#endif
                        && bodyPipeline.PipelineElements[0] is CommandExpressionAst bodyExpression)
                    {
                        if (HasStatementSeparator(cmdAst, bodyPipeline)
                            || bodyExpression.Redirections.Count != 0)
                        {
                            return null;
                        }

                        return bodyExpression.Expression as ScriptBlockExpressionAst;
                    }

                    break;
                }
            }

            return null;
        }

        private bool HasStatementSeparator(CommandAst statement, Ast nextStatement)
        {
            int separatorStart = statement.CommandElements[statement.CommandElements.Count - 1].Extent.EndOffset;
            int separatorLength = nextStatement.Extent.StartOffset - separatorStart;
            if (separatorLength <= 0)
            {
                return false;
            }

            string script = statement.Extent.EndScriptPosition.GetFullScript();
            string separator = script.Substring(separatorStart, separatorLength);
            if (separator.IndexOf(';') < 0 && separator.IndexOf('&') < 0)
            {
                return false;
            }

            Parser.ParseInput(separator, out Token[] tokens, out ParseError[] errors);
            return tokens.Any(token => token.Kind == TokenKind.Semi || token.Kind == TokenKind.Ampersand);
        }

        /// <summary>
        /// For a command like "gci -path c:", returns the extent of "gci" in the command
        /// </summary>
        private IScriptExtent GetCommandExtent(CommandAst commandAst)
        {
            var cmdName = commandAst.GetCommandName();
            foreach (var cmdElement in commandAst.CommandElements)
            {
                var stringConstExpressinAst = cmdElement as StringConstantExpressionAst;
                if (stringConstExpressinAst != null)
                {
                    if (stringConstExpressinAst.Value.Equals(cmdName))
                    {
                        return stringConstExpressinAst.Extent;
                    }
                }
            }
            return commandAst.Extent;
        }

        /// <summary>
        /// Creates a list containing suggested correction
        /// </summary>
        /// <param name="cmdAst">Command AST of an alias</param>
        /// <param name="cmdletName">Full name of the alias</param>
        /// <returns>Retruns a list of suggested corrections</returns>
        private List<CorrectionExtent> GetCorrectionExtent(CommandAst cmdAst, string cmdletName)
        {
            var corrections = new List<CorrectionExtent>();
            var alias = cmdAst.GetCommandName();
            var description = string.Format(
                CultureInfo.CurrentCulture,
                Strings.AvoidUsingCmdletAliasesCorrectionDescription,
                alias,
                cmdletName);
            var cmdExtent = GetCommandExtent(cmdAst);
            corrections.Add(new CorrectionExtent(
                cmdExtent.StartLineNumber,
                cmdExtent.EndLineNumber,
                cmdExtent.StartColumnNumber,
                cmdExtent.EndColumnNumber,
                cmdletName,
                cmdAst.Extent.File,
                description));
            return corrections;
        }

        /// <summary>
        /// GetName: Retrieves the name of this rule.
        /// </summary>
        /// <returns>The name of this rule</returns>
        public string GetName()
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.NameSpaceFormat, GetSourceName(), Strings.AvoidUsingCmdletAliasesName);
        }

        /// <summary>
        /// GetCommonName: Retrieves the common name of this rule.
        /// </summary>
        /// <returns>The common name of this rule</returns>
        public string GetCommonName()
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.AvoidUsingCmdletAliasesCommonName);
        }

        /// <summary>
        /// GetDescription: Retrieves the description of this rule.
        /// </summary>
        /// <returns>The description of this rule</returns>
        public string GetDescription()
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.AvoidUsingCmdletAliasesDescription);
        }

        /// <summary>
        /// GetSourceType: Retrieves the type of the rule, Builtin, Managed or Module.
        /// </summary>
        public SourceType GetSourceType()
        {
            return SourceType.Builtin;
        }

        /// <summary>
        /// GetSeverity: Retrieves the severity of the rule: error, warning of information.
        /// </summary>
        /// <returns></returns>
        public RuleSeverity GetSeverity()
        {
            return RuleSeverity.Warning;
        }

        /// <summary>
        /// GetSourceName: Retrieves the name of the module/assembly the rule is from.
        /// </summary>
        public string GetSourceName()
        {
            return string.Format(CultureInfo.CurrentCulture, Strings.SourceName);
        }
    }
}
