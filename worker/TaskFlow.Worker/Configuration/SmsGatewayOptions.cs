namespace TaskFlow.Worker.Configuration;

public sealed class SmsGatewayOptions
{
    public string BaseUrl { get; set; } = "https://sms.parsgreen.ir/";
    public string SendPath { get; set; } = "Apiv2/Message/SendSms";
    public string ApiKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 20;
}
