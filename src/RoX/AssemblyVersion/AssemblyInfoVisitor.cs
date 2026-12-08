using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.AssemblyVersion
{
    public class AssemblyInfoVisitor : CSharpSyntaxRewriter
    {
        public AssemblyInfoVisitor(SemanticModel semanticModel) : base()
        {
            _ = semanticModel;
        }

        private enum AttrContent
        {
            RandomString,
            RandomGuid,
            RandomVersion
        }

        private AttributeArgumentListSyntax CreateNewAttributeArgs(AttrContent content)
        {
            string literal = string.Empty;

            switch (content)
            {
                case AttrContent.RandomString:
                    literal = RNG.NextString(RNG.NextInt32(8, 32));
                    break;
                case AttrContent.RandomGuid:
                    literal = RNG.NextGuid();
                    break;
                case AttrContent.RandomVersion:
                    literal = RNG.NextVersion();
                    break;
                default:
                    throw new Exception("Unknown content value");
            }

            return AttributeArgumentList(
                           SingletonSeparatedList(
                               AttributeArgument(
                                   LiteralExpression(
                                       SyntaxKind.StringLiteralExpression,
                                       Literal(literal)))));
        }

        public override SyntaxNode? VisitAttribute(AttributeSyntax node)
        {
            string val = node.Name.ToString();
            AttributeArgumentListSyntax? newNode = null;

            switch (val)
            {
                case "AssemblyTitle":
                case "AssemblyDescription":
                case "AssemblyCompany":
                case "AssemblyConfiguration":
                case "AssemblyProduct":
                case "AssemblyCopyright":
                case "AssemblyTrademark":
                    newNode = CreateNewAttributeArgs(AttrContent.RandomString);
                    break;

                case "AssemblyCulture":
                case "ComVisible":
                    break;

                // The COM type-library GUID is an external identity; randomizing it
                // breaks COM clients bound to the original. Leave it unchanged.
                case "Guid":
                    break;

                // AssemblyVersion is part of the assembly's strong identity. Changing it
                // breaks [InternalsVisibleTo], binding redirects, satellite/resource
                // assembly resolution, and strong-name consistency. Only the display-only
                // file version is randomized.
                case "AssemblyVersion":
                    break;

                case "AssemblyFileVersion":
                    newNode = CreateNewAttributeArgs(AttrContent.RandomVersion);
                    break;

                default:
                    Console.WriteLine($"Unable to process unknown assembly attribute {val}");
                    break;
            }

            if (newNode == null)
            {
                newNode = node.ArgumentList;
            }

            return node.Update(node.Name, newNode);
        }
    }
}
