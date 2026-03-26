using System.Collections.Concurrent;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetEnv;
using Nethereum.Web3;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

// Load .env
var envCandidates = new[]
{
    Path.Combine(AppContext.BaseDirectory, "..", ".env"),
    Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".env"),
    Path.Combine(Directory.GetCurrentDirectory(), ".env"),
};
foreach (var candidate in envCandidates)
{
    if (File.Exists(candidate)) { Env.Load(candidate); break; }
}

// --- Config ---
const string DEAD_CONTRACT = "0xf0197f10eA542A67914eCC0eC5304Dc9df1fAf6F";
const string MULTICALL3 = "0xcA11bde05977b3631167028862bE2a173976CA11";
const int IDLE_PERIOD = 7_776_000; // 90 days in seconds

var rpcUrl = Environment.GetEnvironmentVariable("BASE_RPC_URL") ?? "https://mainnet.base.org";
var botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? "";
var dataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? AppContext.BaseDirectory;
var dataFile = Path.Combine(dataDir, "userdata.json");

if (string.IsNullOrEmpty(botToken))
{
    Console.WriteLine("TELEGRAM_BOT_TOKEN nicht gesetzt!");
    return;
}

var web3 = new Web3(rpcUrl);
var botClient = new TelegramBotClient(botToken);
var cts = new CancellationTokenSource();

// --- User Data (ChatId -> List of wallet addresses) ---
var userData = new ConcurrentDictionary<long, HashSet<string>>(LoadUserData());

Dictionary<long, HashSet<string>> LoadUserData()
{
    try
    {
        if (File.Exists(dataFile))
        {
            var json = File.ReadAllText(dataFile);
            var raw = JsonSerializer.Deserialize<Dictionary<long, List<string>>>(json);
            if (raw != null)
                return raw.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase));
        }
    }
    catch (Exception ex) { Console.WriteLine($"Fehler beim Laden der Userdaten: {ex.Message}"); }
    return new();
}

void SaveUserData()
{
    try
    {
        var toSave = userData.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        File.WriteAllText(dataFile, JsonSerializer.Serialize(toSave, new JsonSerializerOptions { WriteIndented = true }));
    }
    catch (Exception ex) { Console.WriteLine($"Fehler beim Speichern: {ex.Message}"); }
}

// --- Blockchain Helpers ---
byte[] balanceOfSelector = Convert.FromHexString("70a08231");
byte[] lastTransferTimeSelector = Convert.FromHexString("0d2d8a31");
byte[] isClaimableSelector = Convert.FromHexString("292fec04");
byte[] getClaimableAmountSelector = Convert.FromHexString("e12f3a61");

byte[] EncodeAddressCall(byte[] selector, string address)
{
    var data = new byte[36];
    Array.Copy(selector, 0, data, 0, 4);
    var addrBytes = Convert.FromHexString(address.StartsWith("0x") ? address[2..] : address);
    Array.Copy(addrBytes, 0, data, 16, 20);
    return data;
}

async Task<T> RetryAsync<T>(Func<Task<T>> fn, int retries = 3)
{
    for (int i = 0; i < retries; i++)
    {
        try { return await fn(); }
        catch (Exception ex)
        {
            if (i == retries - 1) throw;
            var delay = ex.Message.Contains("429") || ex.Message.Contains("rate") ? 3000 * (i + 1) : 1000 * (i + 1);
            await Task.Delay(delay);
        }
    }
    throw new InvalidOperationException("Unreachable");
}

async Task<List<(bool success, byte[] data)>> ExecuteMulticall(List<(string target, byte[] callData)> calls)
{
    var multicallAbi = @"[{""inputs"":[{""components"":[{""name"":""target"",""type"":""address""},{""name"":""allowFailure"",""type"":""bool""},{""name"":""callData"",""type"":""bytes""}],""name"":""calls"",""type"":""tuple[]""}],""name"":""aggregate3"",""outputs"":[{""components"":[{""name"":""success"",""type"":""bool""},{""name"":""returnData"",""type"":""bytes""}],""name"":""returnData"",""type"":""tuple[]""}],""stateMutability"":""payable"",""type"":""function""}]";
    var mc = web3.Eth.GetContract(multicallAbi, MULTICALL3);
    var aggregate3Fn = mc.GetFunction("aggregate3");

    var inputParam = calls.Select(c => new Call3 { Target = c.target, AllowFailure = true, CallData = c.callData }).ToList();
    var result = await RetryAsync(() => aggregate3Fn.CallDeserializingToObjectAsync<Aggregate3Output>(inputParam));

    return result.ReturnData.Select(r => (r.Success, r.ReturnData)).ToList();
}

BigInteger DecodeBigInteger(byte[] data)
{
    if (data == null || data.Length < 32) return BigInteger.Zero;
    return new Nethereum.ABI.Decoders.IntTypeDecoder().DecodeBigInteger(data);
}

// --- Query wallet status from chain ---
async Task<List<WalletStatus>> QueryWallets(IEnumerable<string> addresses)
{
    var addrList = addresses.ToList();
    if (addrList.Count == 0) return new();

    var calls = new List<(string target, byte[] callData)>();
    foreach (var addr in addrList)
    {
        calls.Add((DEAD_CONTRACT, EncodeAddressCall(balanceOfSelector, addr)));
        calls.Add((DEAD_CONTRACT, EncodeAddressCall(lastTransferTimeSelector, addr)));
        calls.Add((DEAD_CONTRACT, EncodeAddressCall(isClaimableSelector, addr)));
        calls.Add((DEAD_CONTRACT, EncodeAddressCall(getClaimableAmountSelector, addr)));
    }

    var mcResults = await ExecuteMulticall(calls);
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var results = new List<WalletStatus>();

    for (int i = 0; i < addrList.Count; i++)
    {
        var bal = mcResults[i * 4];
        var ltt = mcResults[i * 4 + 1];
        var ic = mcResults[i * 4 + 2];
        var ca = mcResults[i * 4 + 3];

        var balance = bal.success ? DecodeBigInteger(bal.data) : BigInteger.Zero;
        var lastTransfer = ltt.success ? (long)DecodeBigInteger(ltt.data) : 0L;
        var isClaimable = ic.success && ic.data.Length >= 32 && DecodeBigInteger(ic.data) != 0;
        var claimableAmount = ca.success ? DecodeBigInteger(ca.data) : BigInteger.Zero;

        var diggableAt = lastTransfer + IDLE_PERIOD;
        var timeLeft = diggableAt - now;

        results.Add(new WalletStatus
        {
            Address = addrList[i],
            Balance = balance,
            LastTransferTs = lastTransfer,
            DiggableAt = diggableAt,
            TimeLeftSeconds = timeLeft,
            IsClaimable = isClaimable,
            ClaimableAmount = claimableAmount
        });
    }

    return results;
}

// --- Formatting ---
string FormatDead(BigInteger wei)
{
    var eth = (double)wei / 1e18;
    if (eth >= 1_000_000) return $"{eth / 1_000_000:F2}M";
    if (eth >= 1_000) return $"{eth / 1_000:F2}K";
    return $"{eth:F2}";
}

string ShortAddr(string addr) =>
    addr.Length >= 10 ? addr[..6] + "..." + addr[^4..] : addr;

string FormatTimeLeft(long seconds)
{
    if (seconds <= 0) return "JETZT CLAIMBAR";
    var ts = TimeSpan.FromSeconds(seconds);
    if (ts.TotalDays >= 1)
        return $"{(int)ts.TotalDays}d {ts.Hours}h {ts.Minutes}m";
    if (ts.TotalHours >= 1)
        return $"{ts.Hours}h {ts.Minutes}m";
    return $"{ts.Minutes}m {ts.Seconds}s";
}

string FormatDateTime(long ts) =>
    DateTimeOffset.FromUnixTimeSeconds(ts).ToOffset(TimeSpan.FromHours(1)).ToString("dd.MM.yyyy HH:mm");

string BuildStatusMessage(List<WalletStatus> wallets)
{
    var sb = new StringBuilder();
    sb.AppendLine("<b>DEAD Inaktive Tracker</b>");
    sb.AppendLine();

    foreach (var w in wallets)
    {
        var link = $"<a href=\"https://basescan.org/address/{w.Address}\">{ShortAddr(w.Address)}</a>";

        if (w.Balance == BigInteger.Zero)
        {
            sb.AppendLine($"{link}");
            sb.AppendLine($"  Keine DEAD Token");
            sb.AppendLine();
            continue;
        }

        sb.AppendLine($"{link}");
        sb.AppendLine($"  Balance: {FormatDead(w.Balance)} DEAD");

        if (w.IsClaimable)
        {
            sb.AppendLine($"  Status: CLAIMBAR");
            if (w.ClaimableAmount > 0)
                sb.AppendLine($"  Claimbar: {FormatDead(w.ClaimableAmount)} DEAD");
        }
        else
        {
            sb.AppendLine($"  Claimbar in: {FormatTimeLeft(w.TimeLeftSeconds)}");
            sb.AppendLine($"  Claimbar ab: {FormatDateTime(w.DiggableAt)}");
        }
        sb.AppendLine();
    }

    return sb.ToString().TrimEnd();
}

// --- Telegram ---
async Task SendMsg(long chatId, string text)
{
    await botClient.SendMessage(chatId, text, parseMode: ParseMode.Html,
        linkPreviewOptions: new Telegram.Bot.Types.LinkPreviewOptions { IsDisabled = true });
}

bool IsValidAddress(string addr) =>
    Regex.IsMatch(addr, @"^0x[a-fA-F0-9]{40}$");

async Task HandleUpdate(Telegram.Bot.Types.Update update)
{
    if (update.Message?.Text == null) return;
    var chatId = update.Message.Chat.Id;
    var text = update.Message.Text.Trim();

    try
    {
        if (text == "/start" || text == "/help")
        {
            await SendMsg(chatId,
                "<b>DEAD Inaktive Tracker Bot</b>\n\n" +
                "Tracke Wallet-Adressen und sieh wann sie claimbar werden.\n\n" +
                "<b>Befehle:</b>\n" +
                "/add <code>0x...</code> - Wallet hinzufuegen\n" +
                "/remove <code>0x...</code> - Wallet entfernen\n" +
                "/list - Alle gespeicherten Adressen\n" +
                "/status - Status aller Wallets\n" +
                "/clear - Alle Adressen loeschen");
            return;
        }

        if (text.StartsWith("/add"))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await SendMsg(chatId, "Benutzung: /add <code>0x...</code>");
                return;
            }

            var addr = parts[1].Trim().ToLowerInvariant();
            if (!IsValidAddress(addr))
            {
                await SendMsg(chatId, "Ungueltige Wallet-Adresse. Format: <code>0x</code> + 40 Hex-Zeichen");
                return;
            }

            var userAddrs = userData.GetOrAdd(chatId, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (userAddrs.Count >= 20)
            {
                await SendMsg(chatId, "Maximum 20 Adressen erreicht. Entferne zuerst eine mit /remove");
                return;
            }

            if (!userAddrs.Add(addr))
            {
                await SendMsg(chatId, "Adresse ist bereits gespeichert.");
                return;
            }

            SaveUserData();
            await SendMsg(chatId, $"Adresse hinzugefuegt: <code>{addr}</code>\n\nDu trackst jetzt {userAddrs.Count} Adresse(n).");
            return;
        }

        if (text.StartsWith("/remove"))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await SendMsg(chatId, "Benutzung: /remove <code>0x...</code>");
                return;
            }

            var addr = parts[1].Trim().ToLowerInvariant();
            if (!userData.TryGetValue(chatId, out var addrs) || !addrs.Remove(addr))
            {
                await SendMsg(chatId, "Adresse nicht gefunden.");
                return;
            }

            SaveUserData();
            await SendMsg(chatId, $"Adresse entfernt: <code>{addr}</code>\n\nDu trackst jetzt {addrs.Count} Adresse(n).");
            return;
        }

        if (text == "/list")
        {
            if (!userData.TryGetValue(chatId, out var addrs) || addrs.Count == 0)
            {
                await SendMsg(chatId, "Keine Adressen gespeichert. Fuege eine hinzu mit /add <code>0x...</code>");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"<b>Gespeicherte Adressen ({addrs.Count}):</b>\n");
            int n = 1;
            foreach (var a in addrs)
            {
                sb.AppendLine($"{n}. <code>{a}</code>");
                n++;
            }
            await SendMsg(chatId, sb.ToString());
            return;
        }

        if (text == "/status")
        {
            if (!userData.TryGetValue(chatId, out var addrs) || addrs.Count == 0)
            {
                await SendMsg(chatId, "Keine Adressen gespeichert. Fuege eine hinzu mit /add <code>0x...</code>");
                return;
            }

            await SendMsg(chatId, "Lade On-Chain Daten...");
            var wallets = await QueryWallets(addrs);
            await SendMsg(chatId, BuildStatusMessage(wallets));
            return;
        }

        if (text == "/clear")
        {
            if (userData.TryRemove(chatId, out var removed))
            {
                SaveUserData();
                await SendMsg(chatId, $"{removed.Count} Adresse(n) geloescht.");
            }
            else
            {
                await SendMsg(chatId, "Keine Adressen vorhanden.");
            }
            return;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Fehler fuer Chat {chatId}: {ex.Message}");
        await SendMsg(chatId, $"Fehler: {ex.Message[..Math.Min(200, ex.Message.Length)]}");
    }
}

// --- Start ---
Console.WriteLine("DEAD Inaktive Tracker Bot startet...");
Console.WriteLine($"Contract: {DEAD_CONTRACT}");
Console.WriteLine($"RPC: {rpcUrl}");
Console.WriteLine($"Userdaten: {dataFile}");
Console.WriteLine($"Gespeicherte User: {userData.Count}");

await botClient.DeleteWebhook(dropPendingUpdates: true, cancellationToken: cts.Token);

// Register commands in Telegram menu
await botClient.SetMyCommands(new[]
{
    new Telegram.Bot.Types.BotCommand { Command = "status", Description = "Status aller Wallets abfragen" },
    new Telegram.Bot.Types.BotCommand { Command = "add", Description = "Wallet-Adresse hinzufuegen" },
    new Telegram.Bot.Types.BotCommand { Command = "remove", Description = "Wallet-Adresse entfernen" },
    new Telegram.Bot.Types.BotCommand { Command = "list", Description = "Alle gespeicherten Adressen" },
    new Telegram.Bot.Types.BotCommand { Command = "clear", Description = "Alle Adressen loeschen" },
    new Telegram.Bot.Types.BotCommand { Command = "help", Description = "Hilfe anzeigen" },
}, cancellationToken: cts.Token);
Console.WriteLine("Bot-Befehle registriert.");

// Telegram polling
int offset = 0;
Console.WriteLine("Bot laeuft! Ctrl+C zum Beenden.");

Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

while (!cts.Token.IsCancellationRequested)
{
    try
    {
        var updates = await botClient.GetUpdates(offset, timeout: 30, cancellationToken: cts.Token);
        foreach (var u in updates)
        {
            offset = u.Id + 1;
            _ = HandleUpdate(u);
        }
    }
    catch (OperationCanceledException) { break; }
    catch (Exception ex)
    {
        Console.WriteLine($"Polling error: {ex.Message}");
        await Task.Delay(5000);
    }
}

// --- Types ---
class WalletStatus
{
    public string Address { get; set; } = "";
    public BigInteger Balance { get; set; }
    public long LastTransferTs { get; set; }
    public long DiggableAt { get; set; }
    public long TimeLeftSeconds { get; set; }
    public bool IsClaimable { get; set; }
    public BigInteger ClaimableAmount { get; set; }
}

[Nethereum.ABI.FunctionEncoding.Attributes.FunctionOutput]
class Aggregate3Output
{
    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("tuple[]", "returnData", 1)]
    public List<Result> ReturnData { get; set; } = new();
}

class Result
{
    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("bool", "success", 1)]
    public bool Success { get; set; }

    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("bytes", "returnData", 2)]
    public byte[] ReturnData { get; set; } = Array.Empty<byte>();
}

class Call3
{
    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("address", "target", 1)]
    public string Target { get; set; } = "";

    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("bool", "allowFailure", 2)]
    public bool AllowFailure { get; set; }

    [Nethereum.ABI.FunctionEncoding.Attributes.Parameter("bytes", "callData", 3)]
    public byte[] CallData { get; set; } = Array.Empty<byte>();
}
