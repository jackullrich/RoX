using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoX.ControlFlow
{
    // A block owns one logical dispatcher state until its payload completes.
    // Participating decoders may read it, but must never advance or retain it.
    internal readonly record struct BlockStateBinding(int ExpectedState, ExpressionSyntax RuntimeState);

    internal interface IBlockValuePlan
    {
        // Called on original bound syntax during the same walk as local renaming.
        LiteralExpressionSyntax Mark(LiteralExpressionSyntax original);
        // Called after physical state shares/IDs have been allocated by the renderer.
        BlockSyntax Bind(BlockSyntax payload, BlockStateBinding state);
    }
}
