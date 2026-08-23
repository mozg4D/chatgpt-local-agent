namespace Cla.Shared;

public static class ClaConstants
{
    public const int ProtocolVersion = 3;
    public const string Version = "0.2.0";
    public const int LedgerVersion = 1;
    public const int SupervisorPort = 17372;
    public const int WorkerPort = 17373;
    public const string ExtensionId = "omcchndkaphjbidejhlgpmkofhbcfanj";
    public const string ExtensionOrigin = "chrome-extension://omcchndkaphjbidejhlgpmkofhbcfanj";
    public const long DefaultJobTimeoutMs = 7_200_000;
    public const long MaxTimeoutMs = 604_800_000;
    public const int ExecutionQueueCapacity = 8;
}
