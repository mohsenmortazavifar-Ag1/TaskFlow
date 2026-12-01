namespace TaskFlow.Worker.Configuration;

// Retained only for the submission timeout that recovers a Worker interruption.
// No delivery polling is performed.
public sealed class SmsDeliveryOptions
{
    public int SendingTimeoutMinutes { get; set; } = 5;
}
