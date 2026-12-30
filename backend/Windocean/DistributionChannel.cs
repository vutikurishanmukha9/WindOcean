namespace Windocean;

internal static class DistributionChannel
{
    internal static bool IsMicrosoftStore
#if MICROSOFT_STORE
        => true;
#else
        => false;
#endif
}
