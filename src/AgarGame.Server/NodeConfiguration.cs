namespace AgarGame.Server;

public sealed record PeerNode(int NodeId, string Address);

public sealed record NodeConfiguration(
    int NodeId, int Port, IReadOnlyList<PeerNode> Peers, string? AdvertiseAddress)
{
    public string Address => AdvertiseAddress ?? $"http://localhost:{Port}";

    /// <summary>
    /// Processa os argumentos da linha de comando e retorna uma instância de NodeConfiguration.
    /// </summary>
    /// <param name="args">Argumentos recebindo na CLI.</param>
    /// <returns>Configuração do nó.</returns>
    /// <exception cref="ArgumentException">Lançada quando os argumentos são inválidos.</exception>
    public static NodeConfiguration Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) ||
                index + 1 >= args.Length)
            {
                throw new ArgumentException(
                    "Use --id <número> --port <porta> e, opcionalmente, --peers <id=url,...>.");
            }

            values[args[index][2..]] = args[++index];
        }

        if (!values.TryGetValue("id", out var idText) ||
            !int.TryParse(idText, out var nodeId) || nodeId < 1)
        {
            throw new ArgumentException("--id deve ser um inteiro positivo.");
        }

        if (!values.TryGetValue("port", out var portText) ||
            !int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException("--port deve estar entre 1 e 65535.");
        }

        string? advertiseAddress = null;
        if (values.TryGetValue("advertise", out var advertiseText))
        {
            if (!Uri.TryCreate(advertiseText, UriKind.Absolute, out var advertisedUri) ||
                advertisedUri.Scheme is not ("http" or "https") ||
                advertisedUri.Port != port ||
                advertisedUri.AbsolutePath != "/")
            {
                throw new ArgumentException(
                    $"--advertise deve ser uma URL gRPC HTTP(S) na porta {port}, por exemplo http://192.168.1.10:{port}.");
            }

            advertiseAddress = advertisedUri.ToString().TrimEnd('/');
        }

        var peers = new List<PeerNode>();
        if (values.TryGetValue("peers", out var peersText) &&
            !string.IsNullOrWhiteSpace(peersText))
        {
            foreach (var item in peersText.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = item.IndexOf('=');
                if (separator <= 0 ||
                    !int.TryParse(item[..separator], out var peerId) || peerId < 1 ||
                    !Uri.TryCreate(item[(separator + 1)..], UriKind.Absolute, out var address) ||
                    address.Scheme is not ("http" or "https"))
                {
                    throw new ArgumentException(
                        $"Peer inválido '{item}'. Use --peers <id=http://host:porta,...>.");
                }

                if (peerId == nodeId || peers.Any(peer => peer.NodeId == peerId))
                {
                    throw new ArgumentException("IDs de peer devem ser únicos e diferentes do nó local.");
                }

                peers.Add(new PeerNode(peerId, address.ToString().TrimEnd('/')));
            }
        }

        return new NodeConfiguration(nodeId, port, peers, advertiseAddress);
    }
}
