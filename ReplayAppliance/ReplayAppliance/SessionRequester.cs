using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace funscrew;

// ============================================================================================================================
public class SessionRequester
{
  public const string REQUEST_PREFIX = "--BEGIN--";
  public const string RESPONSE_PREFIX = "--START--";
  public const string MESSAGE_SUFFIX = "--END--";

  public SessionRequestOptions Options { get; private set; }

  // --------------------------------------------------------------------------------------------------------------------------
  public SessionRequester(SessionRequestOptions options_)
  {
    Options = options_;
  }

  // --------------------------------------------------------------------------------------------------------------------------
  public SessionRequestResponse RequestSession()
  {

    using (var client = new TcpClient(AddressFamily.InterNetwork))
    {
      client.Connect(Options.Host, Options.Port);

      client.ReceiveTimeout = Options.Timeout;
      using (var stream = client.GetStream())
      {

        var args = new SessionOptions()
        {
          GameName = Options.GameName,
          GameVersion = Options.GameVersion,
          MaxPlayerCount = (ushort)Options.MaxPlayerCount,
          TotalInputSize = (ushort)Options.TotalInputSize,
          PlayerNames = (from x in Options.PlayerNames.Split(",") select x.Trim()).ToArray()
        };
        string argsString = JsonSerializer.Serialize(args);

        var toSend = Encoding.UTF8.GetBytes($"{REQUEST_PREFIX}{argsString}{MESSAGE_SUFFIX}");
        stream.Write(toSend.AsSpan());


        SessionRequestResponse response = ReadMessageFromStream<SessionRequestResponse>(stream, RESPONSE_PREFIX);
        return response;
      }
    }

  }

  // --------------------------------------------------------------------------------------------------------------------------
  // TODO: SHARE:
  // This should go into some kind of shared library....
  public static T ReadMessageFromStream<T>(Stream stream, string prefix, int maxSize = 0x400)
  {
    // Let's get the response.....
    var buffer = new byte[0x400];
    string allData = string.Empty;


    // Read bytes....
    while (true)
    {
      int size = stream.Read(buffer, 0, buffer.Length);
      if (size == 0)
      {
        throw new InvalidOperationException("The connection was closed before the full message arrived!");
      }
      string nextChunk = Encoding.UTF8.GetString(buffer, 0, size);
      allData += nextChunk;

      // TOOD: We have to interpret the data...
      if (allData.Length > maxSize)
      {
        throw new InvalidOperationException("Max data size exceeded!");
      }
      if (allData.EndsWith(MESSAGE_SUFFIX))
      {
        // TODO: We will deserialize the response.
        // This is the end of the response!
        if (!allData.StartsWith(prefix))
        {
          throw new InvalidOperationException("Invalid request data (header)!");
        }

        var checkSize = prefix.Length + MESSAGE_SUFFIX.Length;
        string responseData = allData.Substring(prefix.Length, allData.Length - checkSize);

        var res = JsonSerializer.Deserialize<T>(responseData);
        if (res == null)
        {
          throw new InvalidOperationException($"Could not deserialize response data into the correct type: {typeof(T)}!");
        }

        return res;
      }
    }
  }
}

// ==============================================================================================================================
// TODO: Should this have a 'SessionId' property as well?
public class SessionOptions
{
  public string GameName { get; set; }
  public string GameVersion { get; set; }
  public bool IsRanked { get; set; } = false;

  /// <summary>
  /// NOTE: This says 'max player count', but is really the total count of expected players for the session.  When protocol gets updated, we can think about stuff like absolute max + players jumping in and out of a session.
  /// </summary>
  public uint16_t MaxPlayerCount { get; set; } = 0;
  public uint16_t TotalInputSize { get; set; } = 0;
  public string[] PlayerNames { get; set; }

  public int ConnectTimeout { get; set; } = GGPOConsts.DEFAULT_CONNECT_TIMEOUT;

  /// <summary>
  /// How long to wait for every player to show up, in milliseconds, before the session is dropped.
  /// </summary>
  public int JoinTimeout { get; set; } = GGPOConsts.DEFAULT_JOIN_TIMEOUT;

  // --------------------------------------------------------------------------------------------------------------------------
  /// <returns>What is wrong with these options, or null if they can be used.</returns>
  public string? GetProblem()
  {
    if (string.IsNullOrEmpty(GameName) || GameName.Length > GGPOConsts.MAX_NAME_SIZE || !GameName.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-'))
    {
      return "Invalid game name!";
    }
    if (MaxPlayerCount != GameRecorder.MAX_PLAYERS) { return $"Only {GameRecorder.MAX_PLAYERS} player games can be recorded!"; }
    if (PlayerNames == null || PlayerNames.Length != MaxPlayerCount || PlayerNames.Any(x => x == null)) { return "There must be one name for each player!"; }

    int maxInputSize = GameInput.GAMEINPUT_MAX_BYTES * MaxPlayerCount;
    if (TotalInputSize == 0 || TotalInputSize > maxInputSize || TotalInputSize % MaxPlayerCount != 0) { return "Invalid input size!"; }

    return null;
  }
}

// ============================================================================================================================
public class SessionRequestResponse
{
  public const int CODE_OK = 0;
  public const int CODE_ERROR = 1;

  /// <summary>
  /// Can be an error, or any other message we might want to send....
  /// </summary>
  public string? Message { get; set; } = null;
  public UInt64 SessionId { get; set; } = 0;

  /// <summary>
  /// Code that indicates success (0) or errors (not 0)
  /// </summary>
  public int Code { get; set; } = CODE_OK;
}
