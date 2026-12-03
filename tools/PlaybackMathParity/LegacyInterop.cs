// Only supplies the unused WPF point overload's type plus the original generic
// collection-index guard. No interpolation implementation lives in this shim.
namespace System.Windows
{
    public readonly record struct Point(double X, double Y);
}

namespace MultiFunPlayer.Common
{
    internal static class LegacyIndexExtension
    {
        internal static bool ValidateIndex<T>(this IReadOnlyCollection<T> collection, int index)
            => index >= 0 && index < collection.Count;
    }
}
