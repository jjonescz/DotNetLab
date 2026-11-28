#!/usr/bin/env dotnet

#:property PublishAot=false

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

const string packageName = "me.janjones.dotnetlab";
const string androidPublisherScope = "https://www.googleapis.com/auth/androidpublisher";

if (args is not
    [
        { Length: > 0 } metadataPath,
        { Length: > 0 } releaseNotesPath,
        { Length: > 0 } expectedReleaseTag,
        { Length: > 0 } expectedCommitSha
    ])
{
    Console.Error.WriteLine(
        "Usage: promote-android.cs <staging-metadata.json> <release-notes.txt> <release-tag> <commit-sha>");
    return 1;
}

var serviceAccountJson = Environment.GetEnvironmentVariable("PLAY_SERVICE_ACCOUNT_JSON");
if (string.IsNullOrWhiteSpace(serviceAccountJson))
{
    throw new InvalidOperationException("PLAY_SERVICE_ACCOUNT_JSON is required.");
}

var metadata = JsonNode.Parse(File.ReadAllText(metadataPath))!.AsObject();
var releaseTag = requiredString(metadata, "release_tag");
if (!string.Equals(releaseTag, expectedReleaseTag, StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        $"The staged Android artifact is for release '{releaseTag}', not '{expectedReleaseTag}'.");
}

var commitSha = requiredString(metadata, "commit_sha");
if (!string.Equals(commitSha, expectedCommitSha, StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        $"The staged Android artifact is for commit '{commitSha}', not '{expectedCommitSha}'.");
}

var versionCode = metadata["version_code"]?.GetValue<int>()
    ?? throw new InvalidOperationException("The staging metadata did not contain version_code.");
var releaseNotes = File.ReadAllText(releaseNotesPath).Trim();
if (string.IsNullOrWhiteSpace(releaseNotes))
{
    throw new InvalidOperationException("Release notes cannot be empty.");
}

var accessToken = await getAccessTokenAsync(serviceAccountJson);
using var client = new HttpClient();
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

var edit = await sendAsync(client, HttpMethod.Post, $"/applications/{packageName}/edits", new JsonObject());
var editId = requiredString(edit, "id");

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
await sendAsync(
    client,
    HttpMethod.Put,
    $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}/tracks/production",
    new JsonObject
    {
        ["track"] = "production",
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

await sendAsync(
    client,
    HttpMethod.Post,
    $"/applications/{packageName}/edits/{Uri.EscapeDataString(editId)}:commit?changesInReviewBehavior=ERROR_IF_IN_REVIEW",
    body: null);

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

static string base64Url(byte[] value)
{
    return Convert.ToBase64String(value)
        .TrimEnd('=')
        .Replace('+', '-')
        .Replace('/', '_');
}
