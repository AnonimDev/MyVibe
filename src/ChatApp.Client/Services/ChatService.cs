using Microsoft.AspNetCore.SignalR.Client;
using ChatApp.Shared.Models;

namespace ChatApp.Client.Services;

public class ChatService
{
    private HubConnection? _connection;

    public event Action<Message>? MessageReceived;
    public event Action<Message>? PrivateMessageReceived;
    public event Action<List<string>>? UserListUpdated;
    public event Action<List<string>>? MessagesRead;

    // Call events
    public event Action<CallOffer>? IncomingCall;
    public event Action<CallAnswer>? CallAnswered;
    public event Action<IceCandidateModel>? IceCandidateReceived;
    public event Action? CallDeclined;
    public event Action? CallEnded;
    public event Action? AlreadyLoggedIn;

    // VoIP audio
    public event Action<byte[]>? AudioDataReceived;
    public event Action<byte[]>? VideoDataReceived;
    public event Action<byte[]>? ScreenDataReceived;

    // Channel events
    public event Action<ChannelMsg>? ChannelMessageReceived;
    public event Action<DmMsg>? DirectMessageReceived;
    public event Action<int, string>? UserTyping;
    public event Action<string>? UserOnline;
    public event Action<string>? UserOffline;
    public event Action<string>? VoiceUserJoined;
    public event Action<string>? VoiceUserLeft;
    public event Action<int, List<string>>? VoiceChannelStateChanged;

    public string? ServerUrl { get; private set; }

    public async Task ConnectAsync(string token, string serverUrl = "http://localhost:5000/chat")
    {
        ServerUrl = serverUrl.Replace("/chat", "");
        _connection = new HubConnectionBuilder()
            .WithUrl(serverUrl, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .WithAutomaticReconnect(new[]
            {
                TimeSpan.Zero,
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(30)
            })
            .Build();

        _connection.On<Message>("ReceiveMessage", msg =>
            MessageReceived?.Invoke(msg));

        _connection.On<Message>("ReceivePrivateMessage", msg =>
            PrivateMessageReceived?.Invoke(msg));

        _connection.On<List<string>>("UpdateUserList", users =>
            UserListUpdated?.Invoke(users));

        _connection.On<List<string>>("MessagesRead", ids =>
            MessagesRead?.Invoke(ids));

        // Call signaling
        _connection.On<CallOffer>("IncomingCall", offer =>
            IncomingCall?.Invoke(offer));

        _connection.On<CallAnswer>("CallAnswered", answer =>
            CallAnswered?.Invoke(answer));

        _connection.On<IceCandidateModel>("IceCandidateReceived", ice =>
            IceCandidateReceived?.Invoke(ice));

        _connection.On("CallDeclined", () =>
            CallDeclined?.Invoke());

        _connection.On("CallEnded", () =>
            CallEnded?.Invoke());

        _connection.On("AlreadyLoggedIn", () =>
            AlreadyLoggedIn?.Invoke());

        _connection.On<byte[]>("AudioData", data =>
            AudioDataReceived?.Invoke(data));

        _connection.On<byte[]>("VideoData", data =>
            VideoDataReceived?.Invoke(data));

        _connection.On<byte[]>("ScreenData", data =>
            ScreenDataReceived?.Invoke(data));

        _connection.On<ChannelMsg>("ChannelMessage", msg =>
            ChannelMessageReceived?.Invoke(msg));

        _connection.On<DmMsg>("DirectMessage", msg =>
            DirectMessageReceived?.Invoke(msg));

        _connection.On<string>("UserOnline", user =>
            UserOnline?.Invoke(user));

        _connection.On<string>("UserOffline", user =>
            UserOffline?.Invoke(user));

        _connection.On<string>("VoiceUserJoined", user =>
            VoiceUserJoined?.Invoke(user));

        _connection.On<string>("VoiceUserLeft", user =>
            VoiceUserLeft?.Invoke(user));

        _connection.On<int, string>("UserTyping", (channelId, username) =>
            UserTyping?.Invoke(channelId, username));

        _connection.On<int, List<string>>("VoiceChannelState", (channelId, users) =>
            VoiceChannelStateChanged?.Invoke(channelId, users));

        await _connection.StartAsync();
    }

    public async Task SendAsync(string text)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendMessage", text);
    }

    public async Task SendPrivateAsync(string recipient, string text)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendPrivateMessage", recipient, text);
    }

    public async Task MarkAsReadAsync(List<string> messageIds, string senderUsername)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("MarkAsRead", messageIds, senderUsername);
    }

    // Call methods
    public async Task CallUserAsync(string target, string sdpOffer, bool isVideo)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("CallUser", target, sdpOffer, isVideo);
    }

    public async Task AnswerCallAsync(string caller, string sdpAnswer)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("AnswerCall", caller, sdpAnswer);
    }

    public async Task SendIceCandidateAsync(string target, string candidate, string? sdpMid, int sdpMLineIndex)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendIceCandidate", target, candidate, sdpMid, sdpMLineIndex);
    }

    public async Task DeclineCallAsync(string caller)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("DeclineCall", caller);
    }

    public async Task EndCallAsync(string target)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("EndCall", target);
    }

    public async Task SendAudioAsync(byte[] opusData)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.SendAsync("SendAudio", opusData);
    }

    public async Task SendVideoAsync(byte[] frame)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.SendAsync("SendVideo", frame);
    }

    public async Task SendScreenAsync(byte[] frame)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.SendAsync("SendScreen", frame);
    }

    public async Task StartVoipCallAsync(string target)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("StartVoipCall", target);
    }

    public async Task EndVoipCallAsync()
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("EndVoipCall");
    }

    public async Task SendChannelMessageAsync(int channelId, string text)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendChannelMessage", channelId, text);
    }

    public async Task SendChannelMessageWithReplyAsync(int channelId, string text, long replyToId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendChannelMessageWithReply", channelId, text, replyToId);
    }

    public async Task SendDirectMessageAsync(string recipient, string text)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("SendDirectMessage", recipient, text);
    }

    public async Task JoinChannelAsync(int channelId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("JoinChannel", channelId);
    }

    public async Task LeaveChannelAsync(int channelId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("LeaveChannel", channelId);
    }

    public async Task StartTypingAsync(int channelId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.SendAsync("StartTyping", channelId);
    }

    public async Task JoinVoiceChannelAsync(int channelId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("JoinVoiceChannel", channelId);
    }

    public async Task LeaveVoiceChannelAsync(int channelId)
    {
        if (_connection is not null && _connection.State == HubConnectionState.Connected)
            await _connection.InvokeAsync("LeaveVoiceChannel", channelId);
    }

    public bool IsConnected => _connection?.State == HubConnectionState.Connected;
}

public record ChannelMsg(long Id, int ChannelId, string Username, string Text, DateTime CreatedAt);
public record DmMsg(long Id, string Sender, string Recipient, string Text, DateTime CreatedAt);
