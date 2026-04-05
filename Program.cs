using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetEnv;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using Npgsql;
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
const int DEFAULT_CUSTOM_REMINDER_DAYS = 3;
const int MIN_CUSTOM_REMINDER_DAYS = 1;
const int MAX_CUSTOM_REMINDER_DAYS = 60;
var FIXED_REMINDER_DAYS = new[] { 14, 7, 1 };
var ALERT_CHECK_INTERVAL = TimeSpan.FromMinutes(5);

var rpcUrl = Environment.GetEnvironmentVariable("BASE_RPC_URL") ?? "https://mainnet.base.org";
var botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? "";
var basescanApiKey = Environment.GetEnvironmentVariable("BASESCAN_API_KEY") ?? "";
var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var dataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? AppContext.BaseDirectory;
var dataFile = Path.Combine(dataDir, "userdata.json");
var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL") ?? "";
var postgresConnectionString = BuildPostgresConnectionString(databaseUrl);
var usePostgres = !string.IsNullOrWhiteSpace(postgresConnectionString);
var encryptionKey = GetEncryptionKey();
var persistenceLock = new object();

if (string.IsNullOrEmpty(botToken))
{
    Console.WriteLine("TELEGRAM_BOT_TOKEN is not set.");
    return;
}

var web3 = new Web3(rpcUrl);
var botClient = new TelegramBotClient(botToken);
var cts = new CancellationTokenSource();

if (usePostgres)
{
    try
    {
        EnsurePostgresSchema();
        Console.WriteLine("Storage backend: PostgreSQL");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"PostgreSQL unavailable ({ex.Message}). Falling back to file storage.");
        usePostgres = false;
    }
}

if (!usePostgres)
    Console.WriteLine("Storage backend: file (userdata.json)");

// --- User Data ---
var userData = new ConcurrentDictionary<long, UserState>(LoadUserData());

Dictionary<long, UserState> LoadUserData()
{
    try
    {
        if (usePostgres)
        {
            return LoadUserDataFromPostgres();
        }

        if (File.Exists(dataFile))
        {
            var json = File.ReadAllText(dataFile);
            return ParseUserDataJson(json);
        }
    }
    catch (Exception ex) { Console.WriteLine($"Error loading user data: {ex.Message}"); }
    return new();
}

void SaveUserData()
{
    lock (persistenceLock)
    {
        try
        {
            var toSave = userData.ToDictionary(
                kv => kv.Key,
                kv =>
                {
                    lock (kv.Value.SyncRoot)
                    {
                        return new PersistedUserState
                        {
                            ChatId = EncryptChatId(kv.Key),
                            Wallets = kv.Value.Wallets.Select(EncryptAddress).ToList(),
                            ReminderDays = kv.Value.ReminderDays,
                            SentAlerts = kv.Value.SentAlerts.ToList(),
                            LastWeeklyReportUnix = kv.Value.LastWeeklyReport == DateTimeOffset.MinValue
                                ? 0L
                                : kv.Value.LastWeeklyReport.ToUnixTimeSeconds()
                        };
                    }
                });

            if (usePostgres)
            {
                SaveUserDataToPostgres(toSave);
                return;
            }

            var secureFileModel = toSave.Select(kv => new PersistedUserRecord
            {
                UserKey = GetUserStorageKey(kv.Key),
                Data = kv.Value
            }).ToList();

            File.WriteAllText(dataFile, JsonSerializer.Serialize(secureFileModel, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Console.WriteLine($"Error saving user data: {ex.Message}"); }
    }
}

Dictionary<long, UserState> ParseUserDataJson(string json)
{
    var secureList = JsonSerializer.Deserialize<List<PersistedUserRecord>>(json);
    if (secureList != null && secureList.Count > 0)
    {
        var secureResult = new Dictionary<long, UserState>();
        foreach (var record in secureList)
        {
            if (record.Data == null || string.IsNullOrWhiteSpace(record.Data.ChatId))
                continue;

            try
            {
                var chatId = DecryptChatId(record.Data.ChatId);
                secureResult[chatId] = ToUserState(record.Data);
            }
            catch
            {
                // Ignore invalid rows and continue loading valid entries.
            }
        }

        if (secureResult.Count > 0)
            return secureResult;
    }

    var byModel = JsonSerializer.Deserialize<Dictionary<long, PersistedUserState>>(json);
    if (byModel != null && byModel.Count > 0)
    {
        var result = new Dictionary<long, UserState>();
        foreach (var (fallbackChatId, persisted) in byModel)
        {
            var chatId = fallbackChatId;
            if (!string.IsNullOrWhiteSpace(persisted.ChatId))
            {
                try { chatId = DecryptChatId(persisted.ChatId); }
                catch { }
            }

            result[chatId] = ToUserState(persisted);
        }

        return result;
    }

    var oldModel = JsonSerializer.Deserialize<Dictionary<long, List<string>>>(json);
    if (oldModel != null)
    {
        return oldModel.ToDictionary(
            kv => kv.Key,
            kv => new UserState
            {
                Wallets = new HashSet<string>(kv.Value.Select(v => v.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase),
                ReminderDays = DEFAULT_CUSTOM_REMINDER_DAYS,
                SentAlerts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            });
    }

    return new();
}

UserState ToUserState(PersistedUserState persisted)
{
    var state = new UserState
    {
        ReminderDays = persisted.ReminderDays <= 0 ? DEFAULT_CUSTOM_REMINDER_DAYS : persisted.ReminderDays,
        SentAlerts = new HashSet<string>(persisted.SentAlerts ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase),
        LastWeeklyReport = persisted.LastWeeklyReportUnix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(persisted.LastWeeklyReportUnix)
            : DateTimeOffset.MinValue
    };

    foreach (var stored in persisted.Wallets ?? Enumerable.Empty<string>())
    {
        try
        {
            var decrypted = DecryptAddress(stored);
            if (IsValidAddress(decrypted))
                state.Wallets.Add(decrypted.ToLowerInvariant());
        }
        catch
        {
            if (IsValidAddress(stored))
                state.Wallets.Add(stored.ToLowerInvariant());
        }
    }

    return state;
}

string BuildPostgresConnectionString(string url)
{
    if (string.IsNullOrWhiteSpace(url)) return "";

    try
    {
        var uri = new Uri(url);
        var userInfo = uri.UserInfo.Split(':', 2);
        if (userInfo.Length != 2)
            return "";

        var dbName = uri.AbsolutePath.Trim('/');
        if (string.IsNullOrWhiteSpace(dbName))
            dbName = "postgres";

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port,
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = Uri.UnescapeDataString(userInfo[1]),
            Database = dbName,
            SslMode = SslMode.Require,
            Pooling = true
        };

        return builder.ConnectionString;
    }
    catch
    {
        return "";
    }
}

void EnsurePostgresSchema()
{
    using var conn = new NpgsqlConnection(postgresConnectionString);
    conn.Open();

    const string sql = @"
CREATE TABLE IF NOT EXISTS user_state_secure (
    user_key TEXT PRIMARY KEY,
    data JSONB NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);";

    using var cmd = new NpgsqlCommand(sql, conn);
    cmd.ExecuteNonQuery();
}

Dictionary<long, UserState> LoadUserDataFromPostgres()
{
    var result = new Dictionary<long, UserState>();

    using var conn = new NpgsqlConnection(postgresConnectionString);
    conn.Open();

    using var cmd = new NpgsqlCommand("SELECT data::text FROM user_state_secure", conn);
    using var reader = cmd.ExecuteReader();

    while (reader.Read())
    {
        var json = reader.GetString(0);
        var persisted = JsonSerializer.Deserialize<PersistedUserState>(json);
        if (persisted != null && !string.IsNullOrWhiteSpace(persisted.ChatId))
        {
            long chatId;
            try
            {
                chatId = DecryptChatId(persisted.ChatId);
            }
            catch
            {
                continue;
            }

            result[chatId] = ToUserState(persisted);
        }
    }

    return result;
}

void SaveUserDataToPostgres(Dictionary<long, PersistedUserState> toSave)
{
    using var conn = new NpgsqlConnection(postgresConnectionString);
    conn.Open();

    using var tx = conn.BeginTransaction();

    using (var clearCmd = new NpgsqlCommand("DELETE FROM user_state_secure", conn, tx))
    {
        clearCmd.ExecuteNonQuery();
    }

    foreach (var (chatId, state) in toSave)
    {
        var payload = JsonSerializer.Serialize(state);
        var userKey = GetUserStorageKey(chatId);
        using var upsertCmd = new NpgsqlCommand(@"
INSERT INTO user_state_secure(user_key, data, updated_at)
VALUES (@user_key, @data::jsonb, NOW())
ON CONFLICT (user_key)
DO UPDATE SET data = EXCLUDED.data, updated_at = NOW();", conn, tx);
        upsertCmd.Parameters.AddWithValue("user_key", userKey);
        upsertCmd.Parameters.AddWithValue("data", payload);
        upsertCmd.ExecuteNonQuery();
    }

    tx.Commit();
}

byte[] GetEncryptionKey()
{
    var configured = Environment.GetEnvironmentVariable("WALLET_ENCRYPTION_KEY") ?? "";
    if (!string.IsNullOrWhiteSpace(configured))
    {
        try
        {
            var key = Convert.FromBase64String(configured);
            if (key.Length == 32) return key;
            Console.WriteLine("WALLET_ENCRYPTION_KEY is not 32 bytes (Base64). Using fallback key.");
        }
        catch
        {
            Console.WriteLine("WALLET_ENCRYPTION_KEY is not valid Base64. Using fallback key.");
        }
    }

    return SHA256.HashData(Encoding.UTF8.GetBytes($"{botToken}:wallet-storage"));
}

string GetUserStorageKey(long chatId)
{
    using var hmac = new HMACSHA256(encryptionKey);
    var input = Encoding.UTF8.GetBytes(chatId.ToString(CultureInfo.InvariantCulture));
    return Convert.ToHexString(hmac.ComputeHash(input)).ToLowerInvariant();
}

string EncryptChatId(long chatId) => EncryptValue(chatId.ToString(CultureInfo.InvariantCulture));

long DecryptChatId(string payload)
{
    var plain = DecryptValue(payload);
    if (!long.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out var chatId))
        throw new InvalidOperationException("Invalid chat id payload");

    return chatId;
}

string BuildAlertKey(string address, long diggableAt, int days)
{
    var input = Encoding.UTF8.GetBytes($"{address.ToLowerInvariant()}|{diggableAt}|{days}");
    using var hmac = new HMACSHA256(encryptionKey);
    return Convert.ToHexString(hmac.ComputeHash(input)).ToLowerInvariant();
}

string EncryptAddress(string address)
{
    return EncryptValue(address);
}

string DecryptAddress(string payload)
{
    return DecryptValue(payload);
}

string EncryptValue(string value)
{
    var nonce = RandomNumberGenerator.GetBytes(12);
    var plain = Encoding.UTF8.GetBytes(value);
    var cipher = new byte[plain.Length];
    var tag = new byte[16];

    using var aes = new AesGcm(encryptionKey, 16);
    aes.Encrypt(nonce, plain, cipher, tag);

    var payload = new byte[nonce.Length + tag.Length + cipher.Length];
    Buffer.BlockCopy(nonce, 0, payload, 0, nonce.Length);
    Buffer.BlockCopy(tag, 0, payload, nonce.Length, tag.Length);
    Buffer.BlockCopy(cipher, 0, payload, nonce.Length + tag.Length, cipher.Length);
    return Convert.ToBase64String(payload);
}

string DecryptValue(string payload)
{
    var raw = Convert.FromBase64String(payload);
    if (raw.Length < 28)
        throw new InvalidOperationException("Invalid wallet payload");

    var nonce = raw.AsSpan(0, 12).ToArray();
    var tag = raw.AsSpan(12, 16).ToArray();
    var cipher = raw.AsSpan(28).ToArray();
    var plain = new byte[cipher.Length];

    using var aes = new AesGcm(encryptionKey, 16);
    aes.Decrypt(nonce, cipher, tag, plain);
    return Encoding.UTF8.GetString(plain);
}

// --- Blockchain Helpers ---
byte[] balanceOfSelector = Convert.FromHexString("70a08231");
byte[] lastTransferTimeSelector = Convert.FromHexString("0d2d8a31");
byte[] isClaimableSelector = Convert.FromHexString("292fec04");
byte[] getClaimableAmountSelector = Convert.FromHexString("e12f3a61");
const string UNDEAD_CONTRACT = "0xc338d75f175ea57777ddc3b933bbfa0c1344ad24";

var REWARD_TOKENS = new[]
{
    new RewardToken("0x833589fCD6eDb6E08f4c7C32D4f71b54bdA02913", "USDC",   6),
    new RewardToken("0xd9aAEc86B65D86f6A7B5B1b0c42FFA531710b6CA", "USDbC",  6),
    new RewardToken("0x4200000000000000000000000000000000000006", "WETH",   18),
    new RewardToken("0xcbB7C0000aB88B473b1f5aFd9ef808440eed33Bf", "cbBTC",  8),
};

string dividendTrackerAddress = "";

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

// --- Fee Tracking ---
const long BLOCKS_PER_WEEK = 302_400L;
const string ERC20_TRANSFER_TOPIC = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
const int LOG_CHUNK = 2_000;

bool IsAlchemyRpc() => rpcUrl.Contains("alchemy.com", StringComparison.OrdinalIgnoreCase);

// Alchemy-specific: alchemy_getAssetTransfers (no block-range limit on free tier)
async Task<Dictionary<string, BigInteger>> AlchemyGetTransfers(string wallet, long fromBlock)
{
    var totals = new Dictionary<string, BigInteger>(StringComparer.OrdinalIgnoreCase);
    var contractAddresses = REWARD_TOKENS.Select(t => t.Address).ToArray();
    var fromHex = "0x" + fromBlock.ToString("X");
    string? pageKey = null;

    do
    {
        var p = new Dictionary<string, object?>
        {
            ["fromBlock"]         = fromHex,
            ["toBlock"]           = "latest",
            ["toAddress"]         = wallet,
            ["category"]          = new[] { "erc20" },
            ["contractAddresses"] = contractAddresses,
            ["withMetadata"]      = false,
            ["excludeZeroValue"]  = true,
            ["maxCount"]          = "0x3e8"
        };
        if (pageKey != null) p["pageKey"] = pageKey;

        var body = await RetryAsync(async () =>
        {
            var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "alchemy_getAssetTransfers", @params = new[] { p } });
            var r = await httpClient.PostAsync(rpcUrl, new StringContent(payload, Encoding.UTF8, "application/json"));
            return await r.Content.ReadAsStringAsync();
        });

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("error", out var err))
            throw new Exception(err.TryGetProperty("message", out var m) ? m.GetString() : "Alchemy error");

        var resultEl = doc.RootElement.GetProperty("result");
        foreach (var tx in resultEl.GetProperty("transfers").EnumerateArray())
        {
            if (!tx.TryGetProperty("rawContract", out var rc)) continue;
            var addr = rc.TryGetProperty("address", out var a) ? a.GetString() ?? "" : "";
            var valHex = rc.TryGetProperty("value", out var v) ? v.GetString() ?? "0x0" : "0x0";
            var token = REWARD_TOKENS.FirstOrDefault(t => t.Address.Equals(addr, StringComparison.OrdinalIgnoreCase));
            if (token == null) continue;
            var hex = valHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? valHex[2..] : valHex;
            if (!string.IsNullOrEmpty(hex) && BigInteger.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var amount))
            {
                totals[token.Symbol] = totals.GetValueOrDefault(token.Symbol) + amount;
            }
        }

        pageKey = resultEl.TryGetProperty("pageKey", out var pk) && pk.ValueKind == JsonValueKind.String
            ? pk.GetString() : null;
    }
    while (pageKey != null);

    return totals;
}

// Fallback: raw eth_getLogs in chunks for non-Alchemy RPCs
async Task<List<string>> GetLogsRaw(string tokenAddress, string paddedTo, long fromBlock, long toBlock)
{
    var payload = JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0", id = 1, method = "eth_getLogs",
        @params = new object[] { new { address = tokenAddress,
            fromBlock = "0x" + fromBlock.ToString("X"), toBlock = "0x" + toBlock.ToString("X"),
            topics = new object?[] { ERC20_TRANSFER_TOPIC, null, paddedTo } } }
    });
    var resp = await httpClient.PostAsync(rpcUrl, new StringContent(payload, Encoding.UTF8, "application/json"));
    var body = await resp.Content.ReadAsStringAsync();
    using var doc = JsonDocument.Parse(body);
    if (doc.RootElement.TryGetProperty("error", out var err))
        throw new Exception(err.TryGetProperty("message", out var m) ? m.GetString() : "RPC error");
    var list = new List<string>();
    if (doc.RootElement.TryGetProperty("result", out var arr))
        foreach (var log in arr.EnumerateArray())
            if (log.TryGetProperty("data", out var d)) list.Add(d.GetString() ?? "0x");
    return list;
}

async Task<Dictionary<string, Dictionary<string, BigInteger>>> QueryClaimedFees(List<string> wallets)
{
    var result = new Dictionary<string, Dictionary<string, BigInteger>>(StringComparer.OrdinalIgnoreCase);
    foreach (var w in wallets)
        result[w.ToLowerInvariant()] = new Dictionary<string, BigInteger>(StringComparer.OrdinalIgnoreCase);

    var currentBlock = (long)(await web3.Eth.Blocks.GetBlockNumber.SendRequestAsync()).Value;
    var fromBlock = Math.Max(0L, currentBlock - BLOCKS_PER_WEEK);

    foreach (var wallet in wallets)
    {
        var key = wallet.ToLowerInvariant();
        try
        {
            Dictionary<string, BigInteger> walletTotals;
            if (IsAlchemyRpc())
            {
                walletTotals = await AlchemyGetTransfers(wallet, fromBlock);
            }
            else
            {
                walletTotals = new Dictionary<string, BigInteger>(StringComparer.OrdinalIgnoreCase);
                var paddedWallet = "0x000000000000000000000000" + wallet.Replace("0x", "").ToLowerInvariant();
                var sem = new SemaphoreSlim(5);
                foreach (var token in REWARD_TOKENS)
                {
                    var tasks = new List<Task<List<string>>>();
                    for (var start = fromBlock; start <= currentBlock; start += LOG_CHUNK)
                    {
                        var s = start; var e = Math.Min(s + LOG_CHUNK - 1, currentBlock);
                        tasks.Add(Task.Run(async () =>
                        {
                            await sem.WaitAsync();
                            try   { return await RetryAsync(() => GetLogsRaw(token.Address, paddedWallet, s, e)); }
                            catch { return new List<string>(); }
                            finally { sem.Release(); }
                        }));
                    }
                    var total = BigInteger.Zero;
                    foreach (var t in tasks)
                        foreach (var data in await t)
                        {
                            var hex = data.Replace("0x", "").PadLeft(64, '0');
                            try { total += new BigInteger(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true); }
                            catch { }
                        }
                    if (total > BigInteger.Zero) walletTotals[token.Symbol] = total;
                }
            }

            foreach (var (sym, amt) in walletTotals)
                if (amt > BigInteger.Zero) result[key][sym] = amt;
        }
        catch (Exception ex) { Console.WriteLine($"QueryFees error for {wallet}: {ex.Message}"); }
    }

    return result;
}

string FormatTokenAmount(BigInteger amount, int decimals) =>
    decimals switch
    {
        6  => $"{(double)amount / 1e6:F2}",
        8  => $"{(double)amount / 1e8:F6}",
        _  => $"{(double)amount / 1e18:F6}"
    };

string BuildWeeklyFeeReport(Dictionary<string, Dictionary<string, BigInteger>> fees, List<string> allWallets)
{
    var weekStart = DateTimeOffset.UtcNow.AddDays(-7).ToOffset(TimeSpan.FromHours(1));
    var weekEnd = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(1));
    var sb = new StringBuilder();
    sb.AppendLine("<b>Weekly Fee Report</b>");
    sb.AppendLine($"<i>{weekStart:dd.MM.yyyy} – {weekEnd:dd.MM.yyyy}</i>");
    sb.AppendLine();

    foreach (var wallet in allWallets)
    {
        var key = wallet.ToLowerInvariant();
        var link = $"<a href=\"https://basescan.org/address/{wallet}\">{ShortAddr(wallet)}</a>";
        sb.AppendLine(link);

        fees.TryGetValue(key, out var walletFees);
        var hasAny = walletFees != null && walletFees.Count > 0;

        if (!hasAny)
        {
            sb.AppendLine("  No fees received");
        }
        else
        {
            foreach (var token in REWARD_TOKENS)
            {
                if (walletFees!.TryGetValue(token.Symbol, out var amt) && amt > BigInteger.Zero)
                    sb.AppendLine($"  {token.Symbol}: {FormatTokenAmount(amt, token.Decimals)}");
            }
        }
        sb.AppendLine();
    }

    if (allWallets.Count > 1)
    {
        var totals = new Dictionary<string, BigInteger>(StringComparer.OrdinalIgnoreCase);
        foreach (var wf in fees.Values)
            foreach (var (sym, amt) in wf)
                totals[sym] = totals.GetValueOrDefault(sym) + amt;

        if (totals.Count > 0)
        {
            sb.AppendLine("─────────────────");
            sb.AppendLine("<b>Total</b>");
            foreach (var token in REWARD_TOKENS)
            {
                if (totals.TryGetValue(token.Symbol, out var total) && total > BigInteger.Zero)
                    sb.AppendLine($"  {token.Symbol}: {FormatTokenAmount(total, token.Decimals)}");
            }
        }
    }

    return sb.ToString().TrimEnd();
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
    if (seconds <= 0) return "CLAIMABLE NOW";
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
            sb.AppendLine($"  No DEAD tokens");
            sb.AppendLine();
            continue;
        }

        sb.AppendLine($"{link}");
        sb.AppendLine($"  Balance: {FormatDead(w.Balance)} DEAD");

        if (w.IsClaimable)
        {
            sb.AppendLine($"  Status: CLAIMABLE");
            if (w.ClaimableAmount > 0)
                sb.AppendLine($"  Claimable: {FormatDead(w.ClaimableAmount)} DEAD");
        }
        else
        {
            sb.AppendLine($"  Claimable in: {FormatTimeLeft(w.TimeLeftSeconds)}");
            sb.AppendLine($"  Claimable from: {FormatDateTime(w.DiggableAt)}");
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
                "Track wallet addresses and see when they become claimable.\n\n" +
                "<b>Commands:</b>\n" +
                "/add <code>0x...</code> - Add wallet\n" +
                "/remove <code>0x...</code> - Remove wallet\n" +
                "/list - List all saved wallets\n" +
                "/status - Show status of all wallets\n" +
                "/weeklyreport - Show fee report for the last 7 days\n" +
                "/setreminder <code>days</code> - Set custom pre-alert\n" +
                "/clear - Delete all wallets\n\n" +
                "Fixed alerts: 14, 7, and 1 day before claimable.\n" +
                "Weekly fee report: auto-sent every Monday.");
            return;
        }

        if (text.StartsWith("/add"))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await SendMsg(chatId, "Usage: /add <code>0x...</code>");
                return;
            }

            var addr = parts[1].Trim().ToLowerInvariant();
            if (!IsValidAddress(addr))
            {
                await SendMsg(chatId, "Invalid wallet address. Format: <code>0x</code> + 40 hex characters.");
                return;
            }

            var userState = userData.GetOrAdd(chatId, _ => new UserState());
            int count;
            var tooMany = false;
            var duplicate = false;
            lock (userState.SyncRoot)
            {
                if (userState.Wallets.Count >= 20)
                {
                    tooMany = true;
                }

                if (!tooMany && !userState.Wallets.Add(addr))
                {
                    duplicate = true;
                }

                count = userState.Wallets.Count;
            }

            if (tooMany)
            {
                await SendMsg(chatId, "Maximum of 20 wallets reached. Remove one first with /remove.");
                return;
            }

            if (duplicate)
            {
                await SendMsg(chatId, "Wallet is already saved.");
                return;
            }

            SaveUserData();
            await SendMsg(chatId, $"Wallet added: <code>{addr}</code>\n\nYou now track {count} wallet(s). Wallet addresses are stored encrypted.");
            return;
        }

        if (text.StartsWith("/remove"))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                await SendMsg(chatId, "Usage: /remove <code>0x...</code>");
                return;
            }

            var addr = parts[1].Trim().ToLowerInvariant();
            if (!userData.TryGetValue(chatId, out var userState))
            {
                await SendMsg(chatId, "Wallet not found.");
                return;
            }

            int count;
            var removedAddress = true;
            lock (userState.SyncRoot)
            {
                if (!userState.Wallets.Remove(addr))
                {
                    removedAddress = false;
                }

                count = userState.Wallets.Count;
            }

            if (!removedAddress)
            {
                await SendMsg(chatId, "Wallet not found.");
                return;
            }

            SaveUserData();
            await SendMsg(chatId, $"Wallet removed: <code>{addr}</code>\n\nYou now track {count} wallet(s).");
            return;
        }

        if (text == "/list")
        {
            if (!userData.TryGetValue(chatId, out var userState))
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            List<string> addrs;
            int reminderDays;
            lock (userState.SyncRoot)
            {
                addrs = userState.Wallets.OrderBy(x => x).ToList();
                reminderDays = userState.ReminderDays;
            }

            if (addrs.Count == 0)
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"<b>Saved wallets ({addrs.Count}):</b>\n");
            int n = 1;
            foreach (var a in addrs)
            {
                sb.AppendLine($"{n}. <code>{a}</code>");
                n++;
            }
            sb.AppendLine();
            sb.AppendLine($"Custom pre-alert: {reminderDays} days");
            sb.AppendLine("Fixed pre-alerts: 14, 7, 1 days");
            await SendMsg(chatId, sb.ToString());
            return;
        }

        if (text == "/status")
        {
            if (!userData.TryGetValue(chatId, out var userState))
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            List<string> addrs;
            lock (userState.SyncRoot)
            {
                addrs = userState.Wallets.ToList();
            }

            if (addrs.Count == 0)
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            await SendMsg(chatId, "Loading on-chain data...");
            var wallets = await QueryWallets(addrs);
            await SendMsg(chatId, BuildStatusMessage(wallets));
            return;
        }

        if (text.StartsWith("/setreminder"))
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || !int.TryParse(parts[1], out var days))
            {
                await SendMsg(chatId, "Usage: /setreminder <code>days</code>\nExample: <code>/setreminder 5</code>");
                return;
            }

            if (days < MIN_CUSTOM_REMINDER_DAYS || days > MAX_CUSTOM_REMINDER_DAYS)
            {
                await SendMsg(chatId, $"Please choose a value between {MIN_CUSTOM_REMINDER_DAYS} and {MAX_CUSTOM_REMINDER_DAYS} days.");
                return;
            }

            var state = userData.GetOrAdd(chatId, _ => new UserState());
            lock (state.SyncRoot)
            {
                state.ReminderDays = days;
            }
            SaveUserData();

            await SendMsg(chatId,
                $"Custom pre-alert saved: {days} days before claimable.\n" +
                "You will still receive fixed alerts at 14, 7, and 1 day.");
            return;
        }

        if (text == "/weeklyreport" || text.StartsWith("/weeklyreport@"))
        {
            if (!userData.TryGetValue(chatId, out var reportState))
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            List<string> reportWallets;
            lock (reportState.SyncRoot)
            {
                reportWallets = reportState.Wallets.ToList();
            }

            if (reportWallets.Count == 0)
            {
                await SendMsg(chatId, "No wallets saved. Add one with /add <code>0x...</code>.");
                return;
            }

            await SendMsg(chatId, "Fetching on-chain fee data (this may take ~30s)...");
            var fees = await QueryClaimedFees(reportWallets);
            await SendMsg(chatId, BuildWeeklyFeeReport(fees, reportWallets));
            return;
        }

        if (text == "/debugfees")
        {
            if (!userData.TryGetValue(chatId, out var dbgState)) { await SendMsg(chatId, "No wallets."); return; }
            List<string> dbgWallets;
            lock (dbgState.SyncRoot) { dbgWallets = dbgState.Wallets.ToList(); }

            var curBlock = (long)(await web3.Eth.Blocks.GetBlockNumber.SendRequestAsync()).Value;
            var testFrom = Math.Max(0L, curBlock - BLOCKS_PER_WEEK);
            var sb2 = new StringBuilder();
            sb2.AppendLine("<b>Fee Debug</b>");
            sb2.AppendLine($"RPC: {rpcUrl}");
            sb2.AppendLine($"Range: block {testFrom}–{curBlock} (7 days)");
            sb2.AppendLine();

            foreach (var dbgWallet in dbgWallets)
            {
                sb2.AppendLine($"<code>{dbgWallet}</code>");
                var paddedW = "0x000000000000000000000000" + dbgWallet.Replace("0x", "").ToLowerInvariant();
                foreach (var token in REWARD_TOKENS)
                {
                        try
                    {
                        if (IsAlchemyRpc())
                        {
                            var totals = await AlchemyGetTransfers(dbgWallet, testFrom);
                            var amt = totals.TryGetValue(token.Symbol, out var v) ? v : BigInteger.Zero;
                            sb2.AppendLine($"  {token.Symbol}: {(amt > 0 ? FormatTokenAmount(amt, token.Decimals) : "0")} (Alchemy API)");
                        }
                        else
                        {
                            var logs = await GetLogsRaw(token.Address, paddedW, testFrom, curBlock);
                            sb2.AppendLine($"  {token.Symbol}: {logs.Count} transfer(s) in last {LOG_CHUNK} blocks");
                        }
                    }
                    catch (Exception ex)
                    {
                        sb2.AppendLine($"  {token.Symbol}: ERROR – {ex.Message[..Math.Min(80, ex.Message.Length)]}");
                    }
                }
            }
            await SendMsg(chatId, sb2.ToString());
            return;
        }

        if (text == "/clear")
        {
            if (userData.TryRemove(chatId, out var removed))
            {
                int removedCount;
                lock (removed.SyncRoot)
                {
                    removedCount = removed.Wallets.Count;
                }

                SaveUserData();
                await SendMsg(chatId, $"{removedCount} wallet(s) deleted.");
            }
            else
            {
                await SendMsg(chatId, "No wallets found.");
            }
            return;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error for chat {chatId}: {ex.Message}");
        await SendMsg(chatId, $"Error: {ex.Message[..Math.Min(200, ex.Message.Length)]}");
    }
}

// --- Read Dividend Tracker Address ---
try
{
    var dtAbi = @"[{""inputs"":[],""name"":""dividendTracker"",""outputs"":[{""internalType"":""address"",""name"":"""",""type"":""address""}],""stateMutability"":""view"",""type"":""function""}]";
    var undeadCt = web3.Eth.GetContract(dtAbi, UNDEAD_CONTRACT);
    dividendTrackerAddress = (await undeadCt.GetFunction("dividendTracker").CallAsync<string>()).ToLowerInvariant();
    Console.WriteLine($"Dividend Tracker: {dividendTrackerAddress}");
}
catch (Exception ex)
{
    Console.WriteLine($"Could not read dividend tracker address: {ex.Message}");
}

// --- Start ---
Console.WriteLine("DEAD Inactive Tracker Bot starting...");
Console.WriteLine($"Contract: {DEAD_CONTRACT}");
Console.WriteLine($"RPC: {rpcUrl}");
Console.WriteLine($"Userdaten: {dataFile}");
Console.WriteLine($"Gespeicherte User: {userData.Count}");

await botClient.DeleteWebhook(dropPendingUpdates: true, cancellationToken: cts.Token);

// Register commands in Telegram menu
await botClient.SetMyCommands(new[]
{
    new Telegram.Bot.Types.BotCommand { Command = "status", Description = "Show status for all wallets" },
    new Telegram.Bot.Types.BotCommand { Command = "add", Description = "Add a wallet address" },
    new Telegram.Bot.Types.BotCommand { Command = "remove", Description = "Remove a wallet address" },
    new Telegram.Bot.Types.BotCommand { Command = "list", Description = "List all saved wallets" },
    new Telegram.Bot.Types.BotCommand { Command = "weeklyreport", Description = "Fee report for the last 7 days" },
    new Telegram.Bot.Types.BotCommand { Command = "setreminder", Description = "Set custom pre-alert in days" },
    new Telegram.Bot.Types.BotCommand { Command = "clear", Description = "Delete all wallet addresses" },
    new Telegram.Bot.Types.BotCommand { Command = "help", Description = "Show help" },
}, cancellationToken: cts.Token);
Console.WriteLine("Bot commands registered.");

_ = Task.Run(() => RunAlertLoop(cts.Token), cts.Token);

// Telegram polling
int offset = 0;
Console.WriteLine("Bot is running! Press Ctrl+C to stop.");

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

async Task RunAlertLoop(CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        try
        {
            foreach (var (chatId, state) in userData)
            {
                List<string> wallets;
                int customReminder;
                lock (state.SyncRoot)
                {
                    wallets = state.Wallets.ToList();
                    customReminder = state.ReminderDays;
                }

                if (wallets.Count == 0) continue;

                var statuses = await QueryWallets(wallets);
                var reminderDays = FIXED_REMINDER_DAYS
                    .Append(customReminder)
                    .Where(d => d >= MIN_CUSTOM_REMINDER_DAYS && d <= MAX_CUSTOM_REMINDER_DAYS)
                    .Distinct()
                    .OrderByDescending(d => d)
                    .ToList();

                var shouldPersist = false;
                foreach (var w in statuses)
                {
                    if (w.IsClaimable || w.TimeLeftSeconds <= 0)
                        continue;

                    foreach (var days in reminderDays)
                    {
                        var threshold = days * 24L * 60L * 60L;
                        var lowerBound = (days - 1) * 24L * 60L * 60L;

                        if (w.TimeLeftSeconds <= threshold && w.TimeLeftSeconds > lowerBound)
                        {
                            var alertKey = BuildAlertKey(w.Address, w.DiggableAt, days);
                            var created = false;

                            lock (state.SyncRoot)
                            {
                                created = state.SentAlerts.Add(alertKey);
                            }

                            if (!created) continue;

                            shouldPersist = true;
                            await SendMsg(
                                chatId,
                                $"<b>Reminder ({days} days)</b>\n" +
                                $"Wallet: <code>{w.Address}</code>\n" +
                                $"Claimable in: {FormatTimeLeft(w.TimeLeftSeconds)}\n" +
                                $"Claimable from: {FormatDateTime(w.DiggableAt)}");
                        }
                    }
                }

                if (shouldPersist)
                    SaveUserData();

                // Monday weekly fee report
                var nowUtc = DateTimeOffset.UtcNow;
                if (nowUtc.DayOfWeek == DayOfWeek.Monday)
                {
                    bool shouldSendWeekly;
                    lock (state.SyncRoot)
                    {
                        shouldSendWeekly = (nowUtc - state.LastWeeklyReport).TotalDays >= 6;
                    }

                    if (shouldSendWeekly && wallets.Count > 0)
                    {
                        try
                        {
                            var fees = await QueryClaimedFees(wallets);
                            await SendMsg(chatId, BuildWeeklyFeeReport(fees, wallets));
                            lock (state.SyncRoot) { state.LastWeeklyReport = nowUtc; }
                            SaveUserData();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Weekly report error for {chatId}: {ex.Message}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            break;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Alert loop error: {ex.Message}");
        }

        try
        {
            await Task.Delay(ALERT_CHECK_INTERVAL, token);
        }
        catch (OperationCanceledException)
        {
            break;
        }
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

class UserState
{
    public HashSet<string> Wallets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int ReminderDays { get; set; } = 3;
    public HashSet<string> SentAlerts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset LastWeeklyReport { get; set; } = DateTimeOffset.MinValue;
    public object SyncRoot { get; } = new();
}

class PersistedUserState
{
    public string ChatId { get; set; } = "";
    public List<string> Wallets { get; set; } = new();
    public int ReminderDays { get; set; } = 3;
    public List<string> SentAlerts { get; set; } = new();
    public long LastWeeklyReportUnix { get; set; } = 0;
}

record RewardToken(string Address, string Symbol, int Decimals);

class PersistedUserRecord
{
    public string UserKey { get; set; } = "";
    public PersistedUserState Data { get; set; } = new();
}
