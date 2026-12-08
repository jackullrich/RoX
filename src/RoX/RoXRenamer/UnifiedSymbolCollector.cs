using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Walks a syntax tree once, collecting all renameable symbols into a single set.
    /// Replaces the 9 separate visitor classes from the old architecture.
    /// </summary>
    public sealed class UnifiedSymbolCollector : CSharpSyntaxWalker
    {
        private readonly SemanticModel _model;
        private readonly SymbolFilter _filter;
        private readonly DocumentId _documentId;
        private readonly HashSet<RenameableSymbol> _symbols = new();

        public IReadOnlySet<RenameableSymbol> Symbols => _symbols;

        public UnifiedSymbolCollector(SemanticModel model, SymbolFilter filter, DocumentId documentId)
        {
            _model = model;
            _filter = filter;
            _documentId = documentId;
        }

        public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Namespace);
            base.VisitNamespaceDeclaration(node);
        }

        public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Namespace);
            base.VisitFileScopedNamespaceDeclaration(node);
        }

        public override void VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Class);
            base.VisitClassDeclaration(node);
        }

        public override void VisitStructDeclaration(StructDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Struct);
            base.VisitStructDeclaration(node);
        }

        public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Interface);
            base.VisitInterfaceDeclaration(node);
        }

        public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Enum);
            base.VisitEnumDeclaration(node);
        }

        public override void VisitEnumMemberDeclaration(EnumMemberDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.EnumMember);
            base.VisitEnumMemberDeclaration(node);
        }

        public override void VisitDelegateDeclaration(DelegateDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Delegate);
            base.VisitDelegateDeclaration(node);
        }

        public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Method);
            base.VisitMethodDeclaration(node);
        }

        public override void VisitFieldDeclaration(FieldDeclarationSyntax node)
        {
            // A single FieldDeclarationSyntax can declare multiple variables (e.g., "int a, b, c;")
            foreach (var variable in node.Declaration.Variables)
            {
                var symbol = _model.GetDeclaredSymbol(variable);
                if (symbol is IFieldSymbol fs && _filter.ShouldRename(fs))
                {
                    int depth = ComputeNestingDepth(node);
                    _symbols.Add(new RenameableSymbol(fs, SymbolCategory.Field, depth, _documentId));
                }
            }
            base.VisitFieldDeclaration(node);
        }

        public override void VisitPropertyDeclaration(PropertyDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Property);
            base.VisitPropertyDeclaration(node);
        }

        public override void VisitEventDeclaration(EventDeclarationSyntax node)
        {
            TryAdd(node, SymbolCategory.Event);
            base.VisitEventDeclaration(node);
        }

        public override void VisitEventFieldDeclaration(EventFieldDeclarationSyntax node)
        {
            foreach (var variable in node.Declaration.Variables)
            {
                var symbol = _model.GetDeclaredSymbol(variable);
                if (symbol is IEventSymbol es && _filter.ShouldRename(es))
                {
                    int depth = ComputeNestingDepth(node);
                    _symbols.Add(new RenameableSymbol(es, SymbolCategory.Event, depth, _documentId));
                }
            }
            base.VisitEventFieldDeclaration(node);
        }

        public override void VisitTypeParameter(TypeParameterSyntax node)
        {
            TryAdd(node, SymbolCategory.TypeParameter);
            base.VisitTypeParameter(node);
        }

        public override void VisitVariableDeclarator(VariableDeclaratorSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol is ILocalSymbol ls && _filter.ShouldRename(ls))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(ls, SymbolCategory.LocalVariable, depth, _documentId));
            }
            base.VisitVariableDeclarator(node);
        }

        public override void VisitForEachStatement(ForEachStatementSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol is ILocalSymbol ls && _filter.ShouldRename(ls))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(ls, SymbolCategory.LocalVariable, depth, _documentId));
            }
            base.VisitForEachStatement(node);
        }

        public override void VisitCatchDeclaration(CatchDeclarationSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol is ILocalSymbol ls && _filter.ShouldRename(ls))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(ls, SymbolCategory.LocalVariable, depth, _documentId));
            }
            base.VisitCatchDeclaration(node);
        }

        public override void VisitSingleVariableDesignation(SingleVariableDesignationSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol is ILocalSymbol ls && _filter.ShouldRename(ls))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(ls, SymbolCategory.LocalVariable, depth, _documentId));
            }
            base.VisitSingleVariableDesignation(node);
        }

        public override void VisitParameter(ParameterSyntax node)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol is IParameterSymbol ps && _filter.ShouldRename(ps))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(ps, SymbolCategory.Parameter, depth, _documentId));
            }
            base.VisitParameter(node);
        }

        private void TryAdd(SyntaxNode node, SymbolCategory category)
        {
            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol != null && _filter.ShouldRename(symbol))
            {
                int depth = ComputeNestingDepth(node);
                _symbols.Add(new RenameableSymbol(symbol, category, depth, _documentId));
            }
        }

        private static int ComputeNestingDepth(SyntaxNode node)
        {
            int depth = 0;
            var parent = node.Parent;
            while (parent != null)
            {
                if (parent is TypeDeclarationSyntax or NamespaceDeclarationSyntax
                    or FileScopedNamespaceDeclarationSyntax)
                {
                    depth++;
                }
                parent = parent.Parent;
            }
            return depth;
        }
    }
}
