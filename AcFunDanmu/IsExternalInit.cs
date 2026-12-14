#if !NET5_0_OR_GREATER
namespace System.Runtime.CompilerServices;

/// <summary>Allows records and init-only setters on targets that predate the attribute.</summary>
internal static class IsExternalInit
{
}
#endif
