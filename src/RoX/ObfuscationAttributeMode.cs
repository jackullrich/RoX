namespace RoX
{
    /// <summary>
    /// Controls how <see cref="System.Reflection.ObfuscationAttribute"/> directives
    /// participate in code targeting.
    /// </summary>
    public enum ObfuscationAttributeMode
    {
        /// <summary>Ignore attributes and select code by the normal CLI filters.</summary>
        Ignore,

        /// <summary>Select code by default, allowing attributes to include or exclude it.</summary>
        Honor,

        /// <summary>Select only code explicitly included by an applicable attribute.</summary>
        Require,
    }
}
