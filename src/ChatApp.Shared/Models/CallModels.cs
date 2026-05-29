namespace ChatApp.Shared.Models;

public class CallOffer
{
    public string CallerUsername { get; set; } = string.Empty;
    public string SdpOffer { get; set; } = string.Empty;
    public bool IsVideo { get; set; }
}

public class CallAnswer
{
    public string AnswererUsername { get; set; } = string.Empty;
    public string SdpAnswer { get; set; } = string.Empty;
}

public class IceCandidateModel
{
    public string FromUsername { get; set; } = string.Empty;
    public string Candidate { get; set; } = string.Empty;
    public string? SdpMid { get; set; }
    public int SdpMLineIndex { get; set; }
}
