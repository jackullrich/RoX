namespace RoX.StringEncryption
{
    internal enum CallsiteShape
    {
        DirectReturn,
        StateReturn,
        SinkProxy,
        CompareProxy
    }

    internal enum ContextShape
    {
        None,
        TwoLocals,
        Struct
    }

    internal enum KeyShape
    {
        XorChain,
        AddRotateXor,
        MbaMask,
        SplitLane
    }

    internal enum MutationShape
    {
        None,
        PreMutate,
        PostMutate,
        Both
    }

    internal enum PayloadShape
    {
        ByteArray,
        UIntPacked,
        SplitBytes
    }

    internal enum HelperShape
    {
        DirectMethod,
        DelegateProperty,
        NestedClass
    }

    internal readonly record struct StringShapePlan(
        CallsiteShape Callsite,
        ContextShape Context,
        KeyShape Key,
        MutationShape Mutation,
        PayloadShape Payload,
        HelperShape Helper,
        int FamilyId);
}
