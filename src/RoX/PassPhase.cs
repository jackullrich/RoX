namespace RoX
{
    /// <summary>
    /// Where a pass sits in the pipeline. Built-in passes keep the explicit order of
    /// <see cref="ObfuscationPipeline.CreateDefaultRegistry"/>; their phases must be
    /// non-decreasing along that order. A custom pass runs after every built-in pass of
    /// its own phase and before the first pass of the next phase.
    /// </summary>
    public enum PassPhase
    {
        /// <summary>
        /// Before the code generators. Everything a pass emits here is still seen by
        /// virtualization, string encryption, constant encoding, flattening and renaming.
        /// </summary>
        Prepare = 0,

        /// <summary>
        /// With the code generators (VM, P/Invoke, proxies, strings, constants). A custom
        /// pass here runs after them, so its output is flattened and renamed but its
        /// literals are not encoded. This is the default.
        /// </summary>
        Generate = 1,

        /// <summary>After structural passes (opaque predicates, control flow), before naming.</summary>
        Structure = 2,

        /// <summary>After namespace flattening and renaming. Names are final here.</summary>
        Naming = 3,
    }
}
