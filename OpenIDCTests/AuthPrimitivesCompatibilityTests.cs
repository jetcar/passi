using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpenIDC.Helpers;
using OpenIDC.Models;
using OpenIDC.Services;
using RedisClient;

namespace OpenIDCTests
{
    public class AuthPrimitivesCompatibilityTests
    {
        private static IEnumerable<TestCaseData> Cases(string section)
        {
            var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName,
                       "backend-contracts", "auth-primitives.v1.json")))
                directory = directory.Parent;

            if (directory == null)
                throw new FileNotFoundException("Cannot locate shared backend compatibility fixtures.");

            // Disable automatic date parsing: fixtures are language-neutral JSON wire values.
            using var reader = new JsonTextReader(File.OpenText(Path.Combine(directory.FullName,
                "backend-contracts", "auth-primitives.v1.json")))
            { DateParseHandling = DateParseHandling.None, CloseInput = true };
            var fixture = JObject.Load(reader);
            if ((int)fixture["schemaVersion"] != 1)
                throw new InvalidDataException("Unsupported compatibility fixture version.");
            foreach (var item in fixture[section])
                yield return new TestCaseData(item).SetName(section + ": " + (string)item["name"]);
        }

        private static IEnumerable<TestCaseData> PkceCases() => Cases("pkce");
        private static IEnumerable<TestCaseData> SecretCases() => Cases("clientSecrets");
        private static IEnumerable<TestCaseData> RedisCases() => Cases("redis");

        [TestCaseSource(nameof(PkceCases))]
        public void PkceMatchesSharedContract(JToken item)
        {
            Assert.That(PkceHelper.ValidateCodeChallenge((string)item["verifier"],
                (string)item["challenge"], (string)item["method"]), Is.EqualTo((bool)item["valid"]));
        }

        [TestCaseSource(nameof(SecretCases))]
        public void ClientSecretMatchesSharedContract(JToken item)
        {
            Assert.That(ClientSecretHasher.Verify((string)item["secret"], (string)item["hash"]),
                Is.EqualTo((bool)item["valid"]));
            if ((bool)item["valid"])
                Assert.That(ClientSecretHasher.Hash((string)item["secret"]), Is.EqualTo((string)item["hash"]));
        }

        [TestCaseSource(nameof(RedisCases))]
        public async Task RedisStoredBytesAndModelsMatchSharedContract(JToken item)
        {
            var type = (string)item["type"] switch
            {
                "OpenIDC.Models.AuthorizationCode" => typeof(AuthorizationCode),
                "OpenIDC.Models.RefreshToken" => typeof(RefreshToken),
                _ => throw new InvalidDataException("Unknown Redis contract model.")
            };
            var model = JsonConvert.DeserializeObject(item["payload"].ToString(), type);
            var json = JsonConvert.SerializeObject(model);
            // This is the real serializer used by Set<string>; no object-storing fake is involved.
            var stored = ServiceStack.Text.JsonSerializer.SerializeToString(json);
            Assert.That(stored, Is.EqualTo((string)item["stored"]));

            var decoded = RedisService.DecodeStoredString((string)item["stored"]);
            var restored = JsonConvert.DeserializeObject(decoded, type);
            Assert.That(JsonConvert.SerializeObject(restored), Is.EqualTo(json));
            // Exercise the real store: its logical namespace precedes the token identifier.
            var recordingRedis = new RecordingRedis();
            if (model is AuthorizationCode code)
                await new AuthorizationCodeStore(recordingRedis).ConsumeAuthorizationCodeAsync(code.Code);
            else
                await new RefreshTokenStore(recordingRedis).ConsumeRefreshTokenAsync(((RefreshToken)model).Token);
            Assert.That(recordingRedis.TypedKey, Is.EqualTo((string)item["key"]));
            // The regression being guarded: consuming raw Redis bytes as an object must fail.
            Assert.Throws<JsonSerializationException>(() => JsonConvert.DeserializeObject(stored, type));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RealStoreWritesAndConsumesTheSameTypedRedisKey(bool authorizationCode)
        {
            var redis = new RecordingRedis();
            string id;
            string writtenKey;
            if (authorizationCode)
            {
                var store = new AuthorizationCodeStore(redis);
                id = await store.CreateAuthorizationCodeAsync(new AuthorizationCode());
                writtenKey = redis.TypedKey;
                Assert.That(redis.Expiry, Is.EqualTo(TimeSpan.FromMinutes(5)));
                await store.ConsumeAuthorizationCodeAsync(id);
            }
            else
            {
                var store = new RefreshTokenStore(redis);
                id = await store.CreateRefreshTokenAsync(new RefreshToken());
                writtenKey = redis.TypedKey;
                Assert.That(redis.Expiry, Is.EqualTo(TimeSpan.FromDays(30)));
                await store.ConsumeRefreshTokenAsync(id);
            }
            Assert.That(Guid.TryParseExact(id, "N", out _), Is.True);
            Assert.That(redis.TypedKey, Is.EqualTo(writtenKey));
            Assert.That(writtenKey, Is.EqualTo(authorizationCode
                ? "OpenIDC.Models.AuthorizationCode.oidc:authcode:" + id
                : "OpenIDC.Models.RefreshToken.oidc:refresh:" + id));
        }

        [Test]
        public void HistoricalReaderDefaultsAreCharacterizedWithoutTreatingThemAsValidTokens()
        {
            // Newtonsoft accepts incomplete historical JSON. This is reader characterization,
            // not permission to authenticate a token without identifiers, claims or expiry.
            var raw = ServiceStack.Text.JsonSerializer.SerializeToString("{}");
            var code = JsonConvert.DeserializeObject<AuthorizationCode>(RedisService.DecodeStoredString(raw));
            Assert.That(code.Code, Is.Null);
            Assert.That(code.Nonce, Is.Null);
            Assert.That(code.Scopes, Is.Empty);
            Assert.That(code.Claims, Is.Empty);
            Assert.That(code.ExpiresAt, Is.EqualTo(DateTime.MinValue));

            var nullCollections = JsonConvert.DeserializeObject<AuthorizationCode>(
                "{\"Scopes\":null,\"Claims\":null,\"UnrecognizedFutureField\":true}");
            Assert.That(nullCollections.Scopes, Is.Null);
            Assert.That(nullCollections.Claims, Is.Null);
        }

        // Records the actual generic type and logical key passed by the production stores.
        // RedisService prefixes every logical key with typeof(T).FullName + ".".
        private sealed class RecordingRedis : IRedisService
        {
            public string TypedKey { get; private set; }
            public TimeSpan Expiry { get; private set; }
            public void Add<T>(string key, T item, TimeSpan expire)
            {
                TypedKey = typeof(T).FullName + "." + key;
                Expiry = expire;
            }
            public T GetAndDelete<T>(string key)
            {
                TypedKey = typeof(T).FullName + "." + key;
                return default;
            }
            public void Add<T>(string key, T item) => throw new NotSupportedException();
            public T Get<T>(string key) => throw new NotSupportedException();
            public void Delete<T>(string key) => throw new NotSupportedException();
        }
    }
}
