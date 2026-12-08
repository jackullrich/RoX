using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    public sealed partial class ControlFlowFlattener
    {
        internal BlockSyntax FlattenGraph(MethodDeclarationSyntax method, BasicBlockGraph graph, IBlockValuePlan? values = null)
        {
            ReserveNames(method);
            var preamble = graph.Preamble.ToList();
            foreach (var declaration in preamble.OfType<LocalDeclarationStatementSyntax>())
                foreach (var variable in declaration.Declaration.Variables)
                    _reservedNames!.Add(variable.Identifier.ValueText);

            int deadCount = RNG.NextInt32(2, 5);
            int total = graph.Blocks.Count + deadCount;
            var ids = new int[total];
            var used = new HashSet<int>();
            for (int i = 0; i < ids.Length; i++)
            {
                int id;
                do { id = RNG.NextInt32(); } while (!used.Add(id));
                ids[i] = id;
            }
            var variables = Enumerable.Range(0, _options.StateVariables).Select(_ => NextName()).ToArray();
            List<StatementSyntax> Transfer(int target)
            {
                var statements = MakeTransition(variables, ids[target]);
                statements.Add(ContinueStatement());
                return statements;
            }
            var states = new List<DispatchState>();
            for (int i = 0; i < graph.Blocks.Count; i++)
            {
                var block = graph.Blocks[i];
                var payload = Block(block.Statements);
                if (values != null) payload = values.Bind(payload, new BlockStateBinding(ids[i], DecodeState(variables)));
                var statements = payload.Statements.ToList();
                if (block.Condition != null)
                    statements.Add(IfStatement(block.Condition, Block(Transfer(block.Next)),
                        ElseClause(Block(Transfer(block.WhenFalse)))));
                else if (block.Next >= 0)
                    statements.AddRange(Transfer(block.Next));
                states.Add(new DispatchState(ids[i], Block(statements)));
            }
            for (int i = graph.Blocks.Count; i < total; i++)
                states.Add(new DispatchState(ids[i], Block(Transfer(RNG.NextInt32(total)))));
            return FinishDispatcher(method.Body!, preamble, states, variables, ids[graph.Entry]);
        }
    }
}
