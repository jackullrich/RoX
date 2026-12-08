namespace RoX
{
    /// <summary>
    /// Shape of the indirection a proxied call site goes through.
    /// </summary>
    public enum DelegateProxyProfile
    {
        /// <summary>Each call site names the wrapper of its callee directly.</summary>
        Direct,

        /// <summary>
        /// Each call site passes a seed constant to a generated accessor that computes
        /// the slot of its callee in a per-signature delegate table.
        /// </summary>
        Table,

        /// <summary>Each call site picks one of the two shapes from <see cref="RNG"/>.</summary>
        Mixed
    }
}
