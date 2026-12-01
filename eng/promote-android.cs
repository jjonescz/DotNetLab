#!/usr/bin/env dotnet

#:property PublishAot=false

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

const string packageName = "me.janjones.dotnetlab";
const string androidPublisherScope = "https://www.googleapis.com/auth/androidpublisher";

var uploadInternal = args.FirstOrDefault() == "--upload-internal";
var getNextVersionCode = args is ["--next-version-code"];
if (!getNextVersionCode &&
    ((uploadInternal && args.Length != 5) || (!uploadInternal && args.Length != 4)) ||
    args.Any(string.IsNullOrWhiteSpace))
{
    Console.Error.WriteLine(
        "Usage: promote-android.cs --next-version-code\n" +
        "   or: promote-android.cs <staging-metadata.json> <release-notes.txt> <release-tag> <commit-sha>\n" +
        "   or: promote-android.cs --upload-internal <release-file> <release-notes.txt> <version-code> <release-tag>");
    return 1;
}

var serviceAccountJson = Environment.GetEnvironmentVariable("PLAY_SERVICE_ACCOUNT_JSON");
if (string.IsNullOrWhiteSpace(serviceAccountJson))
{
    throw new InvalidOperationException("PLAY_SERVICE_ACCOUNT_JSON is required.");
}

var accessToken = await getAccessTokenAsync(serviceAccountJson);
using var client = new HttpClient
{
    Timeout = TimeSpan.FromMinutes(10),
};
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

if (getNextVersionCode)
{
    var nextEdit = await sendAsync(client, HttpMethod.Post, $"/applications/{packageName}/edits", new JsonObject());
    var nextEditId = requiredString(nextEdit, "id");
    try
    {
        var bundles = await sendAsync(
            client,
            HttpMethod.Get,
            $"/applications/{packageName}/edits/{Uri.EscapeDataString(nextEditId)}/bundles",
            body: null);
        var tracks = await sendAsync(
            client,
            HttpMethod.Get,
            $"/applications/{packageName}/edits/{Uri.EscapeDataString(nextEditId)}/tracks",
            body: null);

        var bundleVersionCodes = bundles["bundles"]?.AsArray()
            .OfType<JsonObject>()
            .Select(bundle => getVersionCode(bundle["versionCode"]))
            ?? [];
        var trackVersionCodes = tracks["tracks"]?.AsArray()
            .OfType<JsonObject>()
            .SelectMany(track => track["releases"]?.AsArray() ?? [])
            .OfType<JsonObject>()
            .SelectMany(release => release["versionCodes"]?.AsArray() ?? [])
            .Select(getVersionCode)
            ?? [];
        var currentMaximum = bundleVersionCodes
            .Concat(trackVersionCodes)
            .DefaultIfEmpty(100_000_000)
            .Max();
        var nextVersionCode = checked(currentMaximum + 1);
        if (nextVersionCode > 2_100_000_000)
        {
            throw new InvalidOperationException(
                $"Next Android version code '{nextVersionCode}' exceeds the Google Play limit.");
        }

        Console.WriteLine(nextVersionCode);
    }
    finally
    {
        await sendAsync(
            client,
            HttpMethod.Delete,
            $"/applications/{packageName}/edits/{Uri.EscapeDataString(nextEditId)}",
            body: null);
    }

    return 0;
}

int versionCode;
string releaseTag;
string releaseNotesPath;
string? releaseFilePath = null;
if (uploadInternal)
{
    releaseFilePath = args[1];
    releaseNotesPath = args[2];
    if (!int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out versionCode))
    {
        throw new InvalidOperationException($"Android version code '{args[3]}' is not an integer.");
    }

    releaseTag = args[4];
}
else
{
    var metadata = JsonNode.Parse(File.ReadAllText(args[0]))!.AsObject();
    releaseTag = requiredString(metadata, "release_tag");
    if (!string.Equals(releaseTag, args[2], StringComparison.Ordinal))
    {
        throw new InvalidOperationException(
            $"The staged Android artifact is for release '{releaseTag}', not '{args[2]}'.");
    }

    var commitSha = requiredString(metadata, "commit_sha");
    if (!string.Equals(commitSha, args[3], StringComparison.Ordinal))
    {
        throw new InvalidOperationException(
            $"The staged Android artifact is for commit '{commitSha}', not '{args[3]}'.");
    }

    versionCode = metadata["version_code"]?.GetValue<int>()
        ?? throw new InvalidOperationException("The staging metadata did not contain version_code.");
    releaseNotesPath = args[1];
}

var releaseNotes = File.ReadAllText(releaseNotesPath).Trim();
if (string.IsNullOrWhiteSpace(releaseNotes))
{
    throw new InvalidOperationException("Release notes cannot be empty.");
}

var edit = await sendAsync(client, HttpMethod.Post, $"/applications/{packageName}/edits", new JsonObject());
var editId = requiredString(edit, "id");

if (uploadInternal)
{
    Console.WriteLine($"Uploading Android version code {versionCode} for {releaseTag} to the internal track.");
    var bundle = await sendFileAsync(
        client,
        $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}/bundles",
        releaseFilePath!);
    var uploadedVersionCode = bundle["versionCode"]?.GetValue<int>()
        ?? throw new InvalidOperationException("Google Play did not return the uploaded Android version code.");
    if (uploadedVersionCode != versionCode)
    {
        throw new InvalidOperationException(
            $"Google Play assigned version code {uploadedVersionCode}, expected {versionCode}.");
    }

    await updateTrackAsync(client, editId, "internal", versionCode, releaseTag, releaseNotes);
    await commitAsync(client, editId);
    Console.WriteLine("Android internal-track release committed.");
    return 0;
}

var productionTrack = await sendAsync(
    client,
    HttpMethod.Get,
    $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}/tracks/production",
    body: null);
var existingRelease = productionTrack["releases"]?.AsArray()
    .OfType<JsonObject>()
    .FirstOrDefault(release =>
    {
        var status = release["status"]?.GetValue<string>();
        return (string.Equals(status, "completed", StringComparison.Ordinal) ||
                string.Equals(status, "inProgress", StringComparison.Ordinal)) &&
            release["versionCodes"]?.AsArray()
                .Select(value => value?.GetValue<string>())
                .Contains(versionCode.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal) == true;
    });
if (existingRelease is not null)
{
    Console.WriteLine(
        $"Android version code {versionCode} for {releaseTag} is already submitted with status " +
        $"'{existingRelease["status"]?.GetValue<string>()}'; nothing to promote.");
    await sendAsync(
        client,
        HttpMethod.Delete,
        $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}",
        body: null);
    return 0;
}

Console.WriteLine($"Promoting Android version code {versionCode} for {releaseTag} to production.");
await updateTrackAsync(client, editId, "production", versionCode, releaseTag, releaseNotes);
await commitAsync(client, editId);

Console.WriteLine("Android production release committed.");
return 0;

static async Task<string> getAccessTokenAsync(string serviceAccountJson)
{
    var serviceAccount = JsonNode.Parse(serviceAccountJson)!.AsObject();
    var clientEmail = requiredString(serviceAccount, "client_email");
    var privateKey = requiredString(serviceAccount, "private_key");
    var tokenUri = requiredString(serviceAccount, "token_uri");

    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var header = base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
    var claims = base64Url(JsonSerializer.SerializeToUtf8Bytes(new
    {
        iss = clientEmail,
        scope = androidPublisherScope,
        aud = tokenUri,
        iat = now,
        exp = now + 3600,
    }));
    var signingInput = $"{header}.{claims}";

    using var rsa = RSA.Create();
    rsa.ImportFromPem(privateKey);
    var signature = base64Url(rsa.SignData(
        Encoding.UTF8.GetBytes(signingInput),
        HashAlgorithmName.SHA256,
        RSASignaturePadding.Pkcs1));

    using var client = new HttpClient();
    using var tokenRequestContent = new FormUrlEncodedContent(new Dictionary<string, string>
    {
        ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
        ["assertion"] = $"{signingInput}.{signature}",
    });
    using var response = await client.PostAsync(
        tokenUri,
        tokenRequestContent);

    var responseBody = await response.Content.ReadAsStringAsync();
    ensureSuccess(response, responseBody);
    var token = JsonNode.Parse(responseBody)!.AsObject();
    return requiredString(token, "access_token");
}

static async Task<JsonObject> sendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body)
{
    using var request = new HttpRequestMessage(
        method,
        $"https://androidpublisher.googleapis.com/androidpublisher/v3{path}");
    if (body is not null)
    {
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }

    using var response = await client.SendAsync(request);
    var responseBody = await response.Content.ReadAsStringAsync();
    ensureSuccess(response, responseBody);
    return string.IsNullOrWhiteSpace(responseBody)
        ? new JsonObject()
        : JsonNode.Parse(responseBody)!.AsObject();
}

static async Task<JsonObject> sendFileAsync(HttpClient client, string path, string filePath)
{
    var fileInfo = new FileInfo(filePath);
    using var createUploadRequest = new HttpRequestMessage(
        HttpMethod.Post,
        $"https://androidpublisher.googleapis.com/upload/androidpublisher/v3{path}?uploadType=resumable");
    createUploadRequest.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
    createUploadRequest.Headers.Add("X-Upload-Content-Length", fileInfo.Length.ToString(CultureInfo.InvariantCulture));

    using var createUploadResponse = await client.SendAsync(createUploadRequest);
    var createUploadResponseBody = await createUploadResponse.Content.ReadAsStringAsync();
    ensureSuccess(createUploadResponse, createUploadResponseBody);
    var uploadUri = createUploadResponse.Headers.Location
        ?? throw new InvalidOperationException("Google Play did not return a resumable upload URI.");

    await using var file = fileInfo.OpenRead();
    using var uploadRequest = new HttpRequestMessage(HttpMethod.Put, uploadUri)
    {
        Content = new StreamContent(file),
    };
    uploadRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    uploadRequest.Content.Headers.ContentLength = fileInfo.Length;

    using var response = await client.SendAsync(uploadRequest);
    var responseBody = await response.Content.ReadAsStringAsync();
    ensureSuccess(response, responseBody);
    return JsonNode.Parse(responseBody)?.AsObject()
        ?? throw new InvalidOperationException("Google Play upload did not return a JSON object.");
}

static async Task updateTrackAsync(
    HttpClient client,
    string editId,
    string track,
    int versionCode,
    string releaseTag,
    string releaseNotes)
{
    await sendAsync(
        client,
        HttpMethod.Put,
        $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}/tracks/{track}",
        new JsonObject
        {
            ["track"] = track,
            ["releases"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = releaseTag,
                    ["status"] = "completed",
                    ["versionCodes"] = new JsonArray(versionCode),
                    ["releaseNotes"] = new JsonArray(
                        new JsonObject
                        {
                            ["language"] = "en-US",
                            ["text"] = releaseNotes,
                        }),
                }),
        });
}

static Task<JsonObject> commitAsync(HttpClient client, string editId)
{
    return sendAsync(
        client,
        HttpMethod.Post,
        $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}:commit?changesInReviewBehavior=ERROR_IF_IN_REVIEW",
        body: null);
}

static void ensureSuccess(HttpResponseMessage response, string responseBody)
{
    if (!response.IsSuccessStatusCode)
    {
        throw new InvalidOperationException(
            $"Google Play API returned HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {responseBody}");
    }
}

static string requiredString(JsonObject json, string propertyName)
{
    var value = json[propertyName]?.GetValue<string>();
    if (string.IsNullOrWhiteSpace(value))
    {
        throw new InvalidOperationException($"JSON property '{propertyName}' was missing or empty.");
    }

    return value;
}

static int getVersionCode(JsonNode? value)
{
    if (value is not JsonValue jsonValue)
    {
        throw new InvalidOperationException("Google Play returned an empty version code.");
    }

    if (jsonValue.TryGetValue<int>(out var integerValue))
    {
        return integerValue;
    }

    if (jsonValue.TryGetValue<string>(out var stringValue) &&
        int.TryParse(stringValue, NumberStyles.None, CultureInfo.InvariantCulture, out integerValue))
    {
        return integerValue;
    }

    throw new InvalidOperationException($"Google Play returned invalid version code '{value}'.");
}

static string base64Url(byte[] value)
{
    return Convert.ToBase64String(value)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}
