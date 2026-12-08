namespace RoX.RoXRenamer
{
    /// <summary>
    /// Controls how much source-visible naming compatibility the renamer keeps.
    /// </summary>
    public enum RenameSafetyMode
    {
        /// <summary>
        /// Keeps common reflection, serialization, enum, and externally visible API
        /// contracts while allowing implementation details to be renamed.
        /// </summary>
        Balanced = 0,

        /// <summary>
        /// Uses the balanced rules and conservatively protects every plausible
        /// source candidate when a name or runtime type cannot be resolved.
        /// </summary>
        Strict = 1,

        /// <summary>
        /// Records diagnostics but does not automatically protect symbols. This is
        /// the compatibility mode for callers that deliberately want rename-everything
        /// behavior and accept responsibility for dynamic contracts.
        /// </summary>
        Aggressive = 2
    }
}
