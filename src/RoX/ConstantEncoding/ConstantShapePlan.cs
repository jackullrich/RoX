namespace RoX.ConstantEncoding
{
    internal enum ConstantCallsiteShape
    {
        Stateless,
        Stateful
    }

    internal enum ConstantMaskShape
    {
        XorChain,
        AddRotateXor,
        MbaMask,
        SplitLane
    }

    internal enum ConstantMutationShape
    {
        MixAddXor,
        RotateAdd,
        XorCascade,
        SplitLane
    }

    internal enum ConstantPayloadShape
    {
        Xor,
        AddRotate,
        RotateXor,
        MulOdd
    }

    internal enum ConstantHelperShape
    {
        DirectMethod,
        DelegateProperty,
        NestedClass
    }

    internal readonly record struct ConstantShapePlan(
        ConstantCallsiteShape Callsite,
        ConstantMaskShape Mask,
        ConstantMutationShape Mutation,
        ConstantPayloadShape Payload,
        ConstantHelperShape Helper);
}
