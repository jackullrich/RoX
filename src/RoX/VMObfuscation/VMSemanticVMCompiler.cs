using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation.IR;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace RoX.VMObfuscation
{
    /// <summary>
    /// Coordinates the semantic VM frontend. The initial rollout deliberately owns
    /// conditional-access methods that the legacy syntax compiler rejects; lowering
    /// and emission both fail closed so unsupported semantics leave source untouched.
    /// </summary>
    internal static class VMSemanticVMCompiler
    {
        internal static bool ShouldAttempt(MethodDeclarationSyntax method)
        {
            ArgumentNullException.ThrowIfNull(method);
            return method.Body?.DescendantNodes()
                .OfType<ConditionalAccessExpressionSyntax>()
                .Any() == true;
        }

        internal static VMSemanticCompilationAttempt Compile(
            MethodDeclarationSyntax method,
            SemanticModel model,
            VMOpcodeMapping mapping,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(mapping);

            var lowering = VMIRLowerer.Lower(method, model, cancellationToken);
            if (!lowering.IsSuccess || lowering.Function == null)
                return VMSemanticCompilationAttempt.Failure(lowering.Diagnostics, lowering.CompilerFailure);

            try
            {
                var result = VMIRBytecodeEmitter.Emit(
                    lowering.Function,
                    mapping,
                    model.Compilation);
                return VMSemanticCompilationAttempt.Success(result);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return VMSemanticCompilationAttempt.Failure(
                    $"VM IR emission failed safely: {ex.GetType().Name}: {ex.Message}", ex is not NotSupportedException);
            }
        }
    }

    internal sealed class VMSemanticCompilationAttempt
    {
        private VMSemanticCompilationAttempt(
            VMCompilationResult? result,
            IEnumerable<string>? diagnostics, bool compilerFailure = false)
        {
            Result = result;
            CompilerFailure = compilerFailure;
            Diagnostics = diagnostics == null
                ? ImmutableArray<string>.Empty
                : ImmutableArray.CreateRange(diagnostics);
        }

        internal bool CompilerFailure { get; }
        internal VMCompilationResult? Result { get; }
        internal ImmutableArray<string> Diagnostics { get; }
        internal bool IsSuccess => Result != null && Diagnostics.IsEmpty;

        internal static VMSemanticCompilationAttempt Success(VMCompilationResult result) =>
            new(result, diagnostics: null);

        internal static VMSemanticCompilationAttempt Failure(IEnumerable<string> diagnostics, bool compilerFailure = false) =>
            new(result: null, diagnostics, compilerFailure);

        internal static VMSemanticCompilationAttempt Failure(string diagnostic, bool compilerFailure = false) =>
            new(result: null, new[] { diagnostic }, compilerFailure);
    }
}
