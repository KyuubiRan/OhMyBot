using Grpc.Net.Client;
using OhMyBot.Contracts;
using OhMyBot.Contracts.Grpc;

namespace OhMyBot.QQOfficialGateway;

public interface IQQOfficialCommandRouterClient
{
    Task<GetRoutesResponse> GetRoutesAsync(GetRoutesRequest request, CancellationToken cancellationToken = default);
    Task<CommandResponse> ExecuteCommandAsync(CommandRequest request, CancellationToken cancellationToken = default);
    Task<CommandResponse> ExecuteCallbackAsync(CallbackRequest request, CancellationToken cancellationToken = default);
    Task<CommandResponse> ExecuteMenuSelectionAsync(QqMenuSelectionRequest request, CancellationToken cancellationToken = default);
    Task<BindQqMenuResponse> BindMenuAsync(BindQqMenuRequest request, CancellationToken cancellationToken = default);
    Task<UserProfileResponse> RecordUserProfileAsync(UserProfileRequest request, CancellationToken cancellationToken = default);
}

public sealed class QQOfficialCommandRouterClient : IQQOfficialCommandRouterClient, IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly CommandRouter.CommandRouterClient _client;

    public QQOfficialCommandRouterClient(string address, string accessToken)
    {
        _channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { UseProxy = false },
            Credentials = GrpcAccessCredentials.Create(accessToken),
            MaxReceiveMessageSize = CommandMediaLimits.MaxGrpcMessageBytes,
            MaxSendMessageSize = CommandMediaLimits.MaxGrpcMessageBytes,
            UnsafeUseInsecureChannelCallCredentials = true
        });
        _client = new CommandRouter.CommandRouterClient(_channel);
    }

    public async Task<GetRoutesResponse> GetRoutesAsync(GetRoutesRequest request, CancellationToken cancellationToken = default)
        => await _client.GetRoutesAsync(request, cancellationToken: cancellationToken);
    public async Task<CommandResponse> ExecuteCommandAsync(CommandRequest request, CancellationToken cancellationToken = default)
        => await _client.ExecuteCommandAsync(request, cancellationToken: cancellationToken);
    public async Task<CommandResponse> ExecuteCallbackAsync(CallbackRequest request, CancellationToken cancellationToken = default)
        => await _client.ExecuteCallbackAsync(request, cancellationToken: cancellationToken);
    public async Task<CommandResponse> ExecuteMenuSelectionAsync(QqMenuSelectionRequest request, CancellationToken cancellationToken = default)
        => await _client.ExecuteQqMenuSelectionAsync(request, cancellationToken: cancellationToken);
    public async Task<BindQqMenuResponse> BindMenuAsync(BindQqMenuRequest request, CancellationToken cancellationToken = default)
        => await _client.BindQqMenuAsync(request, cancellationToken: cancellationToken);
    public async Task<UserProfileResponse> RecordUserProfileAsync(UserProfileRequest request, CancellationToken cancellationToken = default)
        => await _client.RecordUserProfileAsync(request, cancellationToken: cancellationToken);
    public void Dispose() => _channel.Dispose();
}
