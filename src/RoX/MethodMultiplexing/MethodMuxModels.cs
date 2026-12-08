using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Generic;

namespace RoX.MethodMultiplexing
{
    /// <summary>
    /// Why a method was left exactly as written. Every rule fails closed: a method
    /// that trips any of them is never merged.
    /// </summary>
    public enum MethodMuxRefusalReason
    {
        /// <summary>Generic, record, interface, unsafe, COM-import, conditional-directive or linked/generated-document type.</summary>
        UnsupportedContainingType,
        NotPrivate,
        Generic,
        Async,
        Iterator,
        Unsafe,
        Extern,
        Partial,
        /// <summary>Any other modifier (new, virtual, override, readonly, ...).</summary>
        UnsupportedModifier,
        /// <summary>ref/out/in/params/optional/scoped/this parameters, or parameters with attributes.</summary>
        UnsupportedParameter,
        /// <summary>Pointer, ref-like, unresolved, or by-reference types in the signature.</summary>
        UnsupportedSignatureType,
        HasAttributes,
        /// <summary>Explicit interface implementations and other non-ordinary methods.</summary>
        NotOrdinaryMethod,
        EntryPoint,
        /// <summary>The name is one the compiler binds by pattern (GetEnumerator, Add, Dispose, ...).</summary>
        CompilerPatternName,
        PreprocessorDirective,
        VmStub,
        /// <summary>Missing body or syntax errors.</summary>
        UnsupportedBody,
        RenameSafetyProtected,
        ExcludedByPolicy,
        /// <summary>Used as a method group, delegate target, or documentation reference.</summary>
        MethodGroupReference,
        NameofReference,
        /// <summary>A same-named reference could not be resolved to exactly one symbol.</summary>
        AmbiguousReference,
        /// <summary>A call site is dynamic, lives in a generated document, or has an unexpected shape.</summary>
        UnsupportedCallSite,
        CallSiteExcludedByPolicy,
        /// <summary>No visible direct call: dead code or invoked by means the analysis cannot see.</summary>
        NoDirectCallSite,
        CompileErrors,
        /// <summary>The body observes its own method identity (caller-info attributes, stack inspection).</summary>
        ObservesMethodIdentity,
        UnsupportedControlFlow,
        /// <summary>An enhanced dispatch group would edit a document with a source-text/line contract.</summary>
        SourceTextContract,
    }

    public sealed record MethodMuxRefusal(string Method, MethodMuxRefusalReason Reason);

    /// <summary>
    /// Methods can only share a merged method when every part of this key matches:
    /// the same type declaration, static-ness, directive-free segment of the file,
    /// and an identical return/parameter type list.
    /// </summary>
    internal readonly record struct MuxBucketKey(
        DocumentId DocumentId,
        TextSpan TypeSpan,
        bool IsStatic,
        int Segment,
        string Signature);

    internal readonly record struct MuxCallSite(DocumentId DocumentId, TextSpan InvocationSpan);

    internal sealed class MuxCandidate
    {
        public required IMethodSymbol Symbol { get; init; }
        public required DocumentId DocumentId { get; init; }
        public required MethodDeclarationSyntax Declaration { get; init; }
        public required TypeDeclarationSyntax TypeDeclaration { get; init; }
        public required SemanticModel Model { get; init; }
        public required MuxBucketKey BucketKey { get; init; }
        public required IReadOnlyList<string> ParameterNames { get; init; }

        public List<MuxCallSite> CallSites { get; } = new();
        public MethodMuxRefusalReason? Refusal { get; private set; }
        public bool NeedsTrailingReturn { get; set; }

        /// <summary>Records the first reason only; a refused method is never reconsidered.</summary>
        public void Refuse(MethodMuxRefusalReason reason) => Refusal ??= reason;
    }

    internal sealed class MuxMemberPlan
    {
        public required TextSpan DeclarationSpan { get; init; }
        public required int Selector { get; init; }
        public required bool NeedsTrailingReturn { get; init; }
        public required IReadOnlyList<string> ParameterNames { get; init; }
        public required IReadOnlyList<MuxCallSite> CallSites { get; init; }
    }

    internal sealed class MuxGroupPlan
    {
        public MethodMuxDispatch Dispatch { get; set; }
        public int SelectorXor { get; set; }
        public int SelectorOffset { get; set; }
        internal int EncodeSelector(int selector) => unchecked((selector - SelectorOffset) ^ SelectorXor);
        public required int Id { get; init; }
        public required DocumentId DocumentId { get; init; }
        public required TextSpan TypeSpan { get; init; }
        public required string MergedName { get; init; }
        public required string SelectorName { get; init; }
        public required bool IsStatic { get; init; }
        public required bool ReturnsVoid { get; init; }

        /// <summary>
        /// One entry per original parameter. <c>null</c> keeps the name every member
        /// already agrees on; otherwise the merged parameter takes this synthetic name
        /// and each case block re-declares the member's own name as a local.
        /// </summary>
        public required IReadOnlyList<string?> SyntheticParameterNames { get; init; }

        /// <summary>Members in declaration order; index 0 is replaced by the merged method.</summary>
        public required IReadOnlyList<MuxMemberPlan> Members { get; init; }

        /// <summary>Member indices in the shuffled order their case sections are emitted.</summary>
        public required IReadOnlyList<int> CaseOrder { get; init; }
    }

    internal sealed class MuxProjectPlan
    {
        public List<MuxGroupPlan> Groups { get; } = new();
        public int EligibleGroupCount { get; set; }

        /// <summary>
        /// Every document that mentioned the name of a merged method. These are the
        /// only places a reference could dangle, so they are re-checked after rewriting.
        /// </summary>
        public HashSet<DocumentId> VerificationDocuments { get; } = new();
    }
}
