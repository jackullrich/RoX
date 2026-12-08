namespace RoX
{
    using RoX.RoXRenamer;

    public sealed class DelegateProxyOptions
    {
        public int ProxyProbability { get; init; } = 50;
        public DelegateProxyProfile Profile { get; init; } = DelegateProxyProfile.Direct;
    }

    public enum MethodMuxDispatch
    {
        Plain,
        EncodedSwitch,
        IfElse,
        Interleaved
    }

    public sealed class MethodMuxOptions
    {
        public int Probability { get; init; } = 100;
        public int MaxGroupSize { get; init; } = 4;
        public MethodMuxDispatch Dispatch { get; init; }
        public int MaxBlocks { get; init; } = 128;
    }

    public sealed class CoordinatedStateOptions
    {
        public int MaxStatements { get; init; } = 16;
        public int MaxSites { get; init; } = 32;
    }

    public sealed class OpaquePredicateOptions
    {
        public int WrapProbability { get; init; } = 65;
    }

    public enum ControlFlowDispatcher
    {
        Mixed,
        Switch,
        IfElse
    }

    public enum ControlFlowLoop
    {
        Mixed,
        While,
        For,
        DoWhile
    }

    public enum ControlFlowCondition
    {
        Mixed,
        True,
        StateNotEqual,
        StateNonNegative
    }

    public sealed class ControlFlowOptions
    {
        public bool SuppressWarnings { get; init; } = true;
        public bool BasicBlocks { get; init; }
        public int MaxBasicBlocks { get; init; } = 128;
        public ControlFlowDispatcher Dispatcher { get; init; } = ControlFlowDispatcher.Mixed;
        public int Depth { get; init; } = 2;
        public int StateVariables { get; init; } = 2;
        public ControlFlowLoop Loop { get; init; } = ControlFlowLoop.Mixed;
        public ControlFlowCondition Condition { get; init; } = ControlFlowCondition.Mixed;

        internal void Validate()
        {
            if (MaxBasicBlocks is < 8 or > 1024)
                throw new System.ArgumentOutOfRangeException(nameof(MaxBasicBlocks), "Basic-block limit must be between 8 and 1024.");
            if (!System.Enum.IsDefined(Dispatcher))
                throw new System.ArgumentOutOfRangeException(nameof(Dispatcher));
            if (!System.Enum.IsDefined(Loop))
                throw new System.ArgumentOutOfRangeException(nameof(Loop));
            if (!System.Enum.IsDefined(Condition))
                throw new System.ArgumentOutOfRangeException(nameof(Condition));
            if (Depth < 1 || Depth > 4)
                throw new System.ArgumentOutOfRangeException(nameof(Depth), "Dispatcher depth must be between 1 and 4.");
            if (StateVariables < 1 || StateVariables > 4)
                throw new System.ArgumentOutOfRangeException(nameof(StateVariables), "State variable count must be between 1 and 4.");
        }
    }

    public enum ConstantEncodingProfile
    {
        Stateful,
        Masked,
        Mba
    }

    public sealed class ConstantEncoderOptions
    {
        public ConstantEncodingProfile Profile { get; init; } = ConstantEncodingProfile.Stateful;
        public int EncodeProbability { get; init; } = 50;
        public int MinAbsValue { get; init; } = 2;
        public int MinBases { get; init; } = 4;
        public int MaxBases { get; init; } = 8;
        public int StateProbability { get; init; } = 100;
    }

    public enum StringEncryptionProfile
    {
        Mixed,
        Legacy,
        Pooled
    }

    public sealed class StringEncryptionOptions
    {
        public StringEncryptionProfile Profile { get; init; } = StringEncryptionProfile.Mixed;
        public int StateProbability { get; init; } = 70;
        public int SinkProbability { get; init; } = 35;
        public int CompareProbability { get; init; } = 60;
    }

    public sealed class RuntimeArithmeticOptions
    {
        public int Probability { get; init; } = 50;
        public int MaxSitesPerDocument { get; init; } = 128;
        public void Validate()
        {
            if (Probability is < 0 or > 100) throw new System.ArgumentOutOfRangeException(nameof(Probability));
            if (MaxSitesPerDocument is < 1 or > 1024) throw new System.ArgumentOutOfRangeException(nameof(MaxSitesPerDocument));
        }
    }

    public sealed class EncodedIntegerLocalsOptions
    {
        public int Probability { get; init; } = 50;
        public int MaxLocalsPerMethod { get; init; } = 4;
        public void Validate()
        {
            if (Probability is < 0 or > 100) throw new System.ArgumentOutOfRangeException(nameof(Probability));
            if (MaxLocalsPerMethod is < 1 or > 16) throw new System.ArgumentOutOfRangeException(nameof(MaxLocalsPerMethod));
        }
    }

    public enum VMInstructionProfile
    {
        Plain,
        Diverse
    }

    public sealed class VMOptions
    {
        public int Probability { get; init; } = 100;
        public int MinStatements { get; init; } = 3;
        public string? ReportPath { get; init; }
        public VMInstructionProfile InstructionProfile { get; init; }
    }

    public sealed class RenamerOptions
    {
        public RenameMode Mode { get; init; } = RenameMode.Random;
        public RenameSafetyMode SafetyMode { get; init; } = RenameSafetyMode.Balanced;
        public string? SafetyReportPath { get; init; }
        public string? MapOutPath { get; init; }
        public string? MapInPath { get; init; }
        public string? Seed { get; init; }
    }
}
