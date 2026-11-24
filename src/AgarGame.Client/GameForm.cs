using AgarGame.Contracts;
using Grpc.Core;
using Grpc.Net.Client;
using System.Drawing.Drawing2D;

internal sealed class GameForm : Form
{
    private readonly TextBox _name = new() { Width = 130, Text = "Jogador" };
    private readonly TextBox _servers = new() { Width = 330, Text = "http://localhost:5001,http://localhost:5002" };
    private readonly Button _connect = new() { Text = "Conectar", Width = 90 };
    private readonly Label _status = new() { AutoSize = true, Text = "Informe o nome e os servidores." };
    private readonly GameCanvas _canvas = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 25, 37) };
    private readonly CancellationTokenSource _shutdown = new();
    private WorldSnapshot? _world;
    private GameService.GameServiceClient? _client;
    private string? _playerId;
    private string _playerName = string.Empty;
    private string[] _seedAddresses = [];
    private float _targetX;
    private float _targetY;

    public GameForm(string[] args)
    {
        Text = "Agar Online";
        Width = 1000;
        Height = 720;
        MinimumSize = new Size(600, 400);
        KeyPreview = true;

        var nameArg = ReadOption(args, "--name");
        var serversArg = ReadOption(args, "--servers") ?? ReadOption(args, "--server");
        if (nameArg is not null) _name.Text = nameArg;
        if (serversArg is not null) _servers.Text = serversArg;

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 70, Padding = new Padding(8) };
        bar.Controls.Add(new Label { Text = "Nome", AutoSize = true, Margin = new Padding(0, 8, 5, 0) });
        bar.Controls.Add(_name);
        bar.Controls.Add(new Label { Text = "Servidores", AutoSize = true, Margin = new Padding(12, 8, 5, 0) });
        bar.Controls.Add(_servers);
        bar.Controls.Add(_connect);
        bar.Controls.Add(_status);
        Controls.Add(_canvas);
        Controls.Add(bar);

        _connect.Click += (_, _) => StartConnection();
        KeyDown += OnGameKeyDown;
        _canvas.Paint += PaintWorld;
        FormClosed += (_, _) => _shutdown.Cancel();
    }

    private void StartConnection()
    {
        _playerName = _name.Text.Trim();
        if (_playerName.Length is < 1 or > 20)
        {
            _status.Text = "O nome precisa ter de 1 a 20 caracteres.";
            return;
        }

        _seedAddresses = _servers.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (_seedAddresses.Length == 0 || _seedAddresses.Any(address =>
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https")))
        {
            _status.Text = "Informe URLs HTTP(S) separadas por vírgula.";
            return;
        }

        _name.Enabled = false;
        _servers.Enabled = false;
        _connect.Enabled = false;
        _canvas.Focus();
        _ = RunConnectionAsync(_shutdown.Token);
    }

    private async Task RunConnectionAsync(CancellationToken cancellationToken)
    {
        var identityLost = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                SetStatus("Procurando líder...");
                var address = await FindLeaderAsync(cancellationToken);
                if (address is null)
                {
                    await Task.Delay(1000, cancellationToken);
                    continue;
                }

                using var channel = GrpcChannel.ForAddress(address);
                var client = new GameService.GameServiceClient(channel);
                var join = await client.JoinAsync(new JoinRequest
                {
                    PlayerName = _playerName,
                    PlayerId = _playerId ?? string.Empty
                }, deadline: DateTime.UtcNow.AddSeconds(3), cancellationToken: cancellationToken);

                if (join.IdentityLost)
                {
                    // O líder atual não conhece este ID: a partida anterior se perdeu
                    // (por exemplo, todos os servidores reiniciaram). Repetir o mesmo ID
                    // nunca daria certo, então o cliente entra de novo como jogador novo.
                    _playerId = null;
                    identityLost = true;
                    SetStatus("Sua partida anterior foi perdida nos servidores; entrando como novo jogador...");
                    continue;
                }

                if (!join.Accepted)
                {
                    SetStatus(join.Message);
                    await Task.Delay(1000, cancellationToken);
                    continue;
                }

                _playerId = join.PlayerId;
                _client = client;
                SetStatus((identityLost ? "Partida anterior perdida; você recomeçou. " : string.Empty) +
                    $"{join.Message} Líder: {address} | W/A/S/D para mover");
                identityLost = false;
                using var call = client.WatchWorld(new WatchRequest(), cancellationToken: cancellationToken);
                await foreach (var snapshot in call.ResponseStream.ReadAllAsync(cancellationToken))
                {
                    if (IsDisposed) break;
                    BeginInvoke((Action)(() =>
                    {
                        _world = snapshot;
                        var me = snapshot.Players.FirstOrDefault(player => player.Id == _playerId);
                        if (me is not null)
                        {
                            _targetX = me.X;
                            _targetY = me.Y;
                        }
                        else
                        {
                            _status.Text = "Você foi consumido. Feche e abra o cliente para jogar novamente.";
                        }
                        _canvas.Invalidate();
                    }));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (RpcException exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Qualquer código de erro (não só Unavailable) deve levar a uma nova
                // busca pelo líder. Antes, um código inesperado encerrava esta tarefa
                // e a janela parava de reconectar sem avisar.
                SetStatus($"Conexão perdida ({exception.StatusCode}); procurando o novo líder...");
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                SetStatus("Servidor indisponível; tentando reconectar...");
            }
            finally
            {
                _client = null;
            }

            try { await Task.Delay(500, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<string?> FindLeaderAsync(CancellationToken cancellationToken)
    {
        foreach (var seed in _seedAddresses)
        {
            try
            {
                using var channel = GrpcChannel.ForAddress(seed);
                var client = new GameService.GameServiceClient(channel);
                var status = await client.GetStatusAsync(new StatusRequest(),
                    deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(status.LeaderAddress))
                {
                    return status.LeaderAddress;
                }
            }
            // Um endereço com problema não pode impedir a consulta aos próximos.
            catch (RpcException) when (!cancellationToken.IsCancellationRequested) { }
            catch (HttpRequestException) { }
        }

        return null;
    }

    private async void OnGameKeyDown(object? sender, KeyEventArgs e)
    {
        if (_client is null || _playerId is null || _world?.Players.All(player => player.Id != _playerId) != false)
            return;

        const float step = 35;
        switch (e.KeyCode)
        {
            case Keys.W: _targetY -= step; break;
            case Keys.S: _targetY += step; break;
            case Keys.A: _targetX -= step; break;
            case Keys.D: _targetX += step; break;
            default: return;
        }

        e.Handled = true;
        try
        {
            await _client.MoveAsync(new MoveRequest
            {
                PlayerId = _playerId,
                TargetX = _targetX,
                TargetY = _targetY
            }, deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: _shutdown.Token);
        }
        catch (RpcException) { }
        catch (OperationCanceledException) { }
    }

    private void PaintWorld(object? sender, PaintEventArgs e)
    {
        var snapshot = _world;
        if (snapshot is null) return;

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var me = snapshot.Players.FirstOrDefault(player => player.Id == _playerId);
        var centerX = me?.X ?? 500;
        var centerY = me?.Y ?? 500;
        const float scale = 1.4f;
        float X(float worldX) => _canvas.ClientSize.Width / 2f + (worldX - centerX) * scale;
        float Y(float worldY) => _canvas.ClientSize.Height / 2f + (worldY - centerY) * scale;

        using var gridPen = new Pen(Color.FromArgb(34, 46, 63));
        for (var position = 0; position <= 1000; position += 50)
        {
            e.Graphics.DrawLine(gridPen, X(position), Y(0), X(position), Y(1000));
            e.Graphics.DrawLine(gridPen, X(0), Y(position), X(1000), Y(position));
        }
        using var borderPen = new Pen(Color.FromArgb(90, 110, 135), 2);
        e.Graphics.DrawRectangle(borderPen, X(0), Y(0), 1000 * scale, 1000 * scale);

        using var pelletBrush = new SolidBrush(Color.FromArgb(255, 210, 82));
        foreach (var pellet in snapshot.Pellets)
            e.Graphics.FillEllipse(pelletBrush, X(pellet.X) - 4, Y(pellet.Y) - 4, 8, 8);

        foreach (var player in snapshot.Players)
        {
            var radius = MathF.Sqrt(player.Mass) * 2 * scale;
            using var brush = new SolidBrush(player.Id == _playerId
                ? Color.FromArgb(55, 175, 245)
                : Color.FromArgb(240, 105, 125));
            e.Graphics.FillEllipse(brush, X(player.X) - radius, Y(player.Y) - radius,
                radius * 2, radius * 2);
            var label = $"{player.Name} ({player.Mass:0})";
            var size = e.Graphics.MeasureString(label, Font);
            e.Graphics.DrawString(label, Font, Brushes.White,
                X(player.X) - size.Width / 2, Y(player.Y) - radius - size.Height - 2);
        }
    }

    private void SetStatus(string message)
    {
        if (!IsDisposed && IsHandleCreated)
            BeginInvoke((Action)(() => _status.Text = message));
    }

    private static string? ReadOption(string[] args, string option)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], option, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private sealed class GameCanvas : Panel
    {
        public GameCanvas() => DoubleBuffered = true;
    }
}
