using Microsoft.CodeAnalysis;
using System.Threading.Tasks;

namespace RoX
{
    public enum AttributeTargetingSupport
    {
        /// <summary>The pass has not yet been wired to the shared target policy.</summary>
        Unsupported,

        /// <summary>The pass can select class-, member-, and method-owned code.</summary>
        Targetable,

        /// <summary>The pass necessarily transforms project- or solution-wide state.</summary>
        GlobalOnly,
    }

    public interface IObfuscationPass
    {
        string Name { get; }
        string CliName { get; }
        string Description { get; }
        bool EnabledByDefault { get; }

        AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Unsupported;

        /// <summary>
        /// The pipeline phase this pass belongs to. It decides where a custom pass is
        /// inserted; see <see cref="PassPhase"/>.
        /// </summary>
        PassPhase Phase => PassPhase.Generate;

        Task<Solution> ExecuteAsync(PassContext context);
    }
}
