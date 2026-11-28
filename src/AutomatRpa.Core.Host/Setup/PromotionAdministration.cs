using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AutomatRpa.Abstractions.Audit;
using AutomatRpa.Core.Configuration;
using AutomatRpa.Core.Persistence;
using AutomatRpa.Core.Promotion;
using Microsoft.Data.Sqlite;

namespace AutomatRpa.Core.Host.Setup;

/// <summary>The local administration of promotion between separate installations (ADR-010, decisions 3 and 4;
/// RF-018): the installation's signing key and the origins it imports from, each change audited with the
/// operating-system user of the local CLI (RF-020). There is no route of the public API for any of it.</summary>
public sealed class PromotionAdministration(string dataDirectory, SqliteConnection connection, IAuditTrail trail, Func<Installation?> installation, TimeProvider clock)
{
    private readonly PromotionSigningKeys keys = new(dataDirectory);

    /// <summary>The signing keys of this data folder.</summary>
    public PromotionSigningKeys Keys => keys;

    /// <summary>The active key, or null.</summary>
    public PromotionKey? ActiveKey()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            return new PromotionTrust(connection, clock).ActiveKey();
        }
    }

    /// <summary>Records a new signing key and retires the one before, whose stored key the core deletes. With no
    /// <paramref name="keyName"/>, on Linux only, the core creates a development key; otherwise the core opens the
    /// key the CLI created and checks that it signs and that its public key is <paramref name="publicKey"/>.</summary>
    /// <returns>The new key and the id of the retired one.</returns>
    /// <exception cref="ArgumentException">The key cannot be opened, does not sign, or does not match.</exception>
    /// <exception cref="InvalidOperationException">The installation is not set up.</exception>
    public (PromotionKey Active, string? RetiredKeyId) CreateKey(string? provider, string? keyName, byte[]? publicKey, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var current = installation() ?? throw new InvalidOperationException("the installation is not set up");
        string kind;
        string name;
        byte[] spki;
        if (string.IsNullOrEmpty(keyName))
        {
            kind = PromotionSigningKeys.DevelopmentKind;
            name = PromotionSigningKeys.NewName(clock.GetUtcNow());
            spki = keys.CreateDevelopment(name);
        }
        else
        {
            (kind, name, spki) = (provider ?? string.Empty, keyName, publicKey ?? []);
            using var key = keys.Open(kind, name) ?? throw new ArgumentException("the promotion key was not found, or the core's account has no access to it", nameof(keyName));
            var probe = "AutomatRPA promotion key check"u8.ToArray();
            using var check = ECDsa.Create();
            check.ImportSubjectPublicKeyInfo(spki, out _);
            if (key.KeySize != 256 || !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki)
                || !check.VerifyData(probe, key.SignData(probe, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256))
            {
                throw new ArgumentException("the promotion key does not match the public key the CLI recorded, or is not ECDSA P-256", nameof(publicKey));
            }
        }

        PromotionKey active;
        PromotionKey? retired;
        lock (PlatformDatabase.Gate(connection))
        {
            using var transaction = PlatformDatabase.BeginShared(connection);
            (active, retired) = new PromotionTrust(connection, clock).Record(kind, name, spki);
            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "promotion.key_create", "promotion_key", active.Id, active.KeyId, null, actor.Source, "allowed", null,
                new JsonObject { ["provider"] = kind, ["keyId"] = active.KeyId, ["retiredKeyId"] = retired?.KeyId, ["installation"] = current.Id }.ToJsonString()));
            transaction.Commit();
        }

        DeleteRetired(actor);
        return (active, retired?.KeyId);
    }

    /// <summary>Deletes the stored retired keys and marks them deleted, each audited (ADR-010, rotation). A key the
    /// store cannot delete stays retired, to be tried again.</summary>
    public void DeleteRetired(AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            var trust = new PromotionTrust(connection, clock);
            foreach (var key in trust.RetiredKeys())
            {
                try
                {
                    keys.Delete(key.Provider, key.KeyName);
                }
                catch (CryptographicException)
                {
                    continue;
                }

                using var transaction = PlatformDatabase.BeginShared(connection);
                trust.MarkDeleted(key.Id);
                trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "promotion.key_delete", "promotion_key", key.Id, key.KeyId, null, actor.Source, "allowed",
                    null, new JsonObject { ["provider"] = key.Provider, ["keyId"] = key.KeyId }.ToJsonString()));
                transaction.Commit();
            }
        }
    }

    /// <summary>The pinned origins.</summary>
    public IReadOnlyList<PromotionOrigin> Origins()
    {
        lock (PlatformDatabase.Gate(connection))
        {
            return new PromotionTrust(connection, clock).Origins();
        }
    }

    /// <summary>Pins <paramref name="publicKey"/> for an origin, once the administrator confirmed its fingerprint.</summary>
    /// <returns>The origin, or null when the key is pinned already or the name or the installation belong to
    /// another origin.</returns>
    /// <exception cref="ArgumentException">The confirmed fingerprint is not the key's, or the key is not ECDSA P-256.</exception>
    public PromotionOrigin? Pin(string name, string installationId, byte[] publicKey, string confirmedKeyId, AuditActor actor)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(installationId);
        using (var check = ECDsa.Create())
        {
            try
            {
                check.ImportSubjectPublicKeyInfo(publicKey, out _);
            }
            catch (CryptographicException e)
            {
                throw new ArgumentException("the public key is not an ECDSA P-256 key", nameof(publicKey), e);
            }

            if (check.KeySize != 256)
            {
                throw new ArgumentException("the public key is not an ECDSA P-256 key", nameof(publicKey));
            }
        }

        var keyId = PromotionPackage.KeyId(publicKey);
        if (Fingerprint(confirmedKeyId) != Fingerprint(keyId))
        {
            throw new ArgumentException("the confirmed fingerprint is not the fingerprint of this key", nameof(confirmedKeyId));
        }

        lock (PlatformDatabase.Gate(connection))
        {
            using var transaction = PlatformDatabase.BeginShared(connection);
            var origin = new PromotionTrust(connection, clock).Pin(name, installationId, publicKey, actor.Label);
            if (origin is null)
            {
                return null;
            }

            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "promotion.origin_pin", "promotion_origin", origin.Id, origin.Name, null, actor.Source, "allowed",
                null, new JsonObject { ["installationId"] = installationId, ["keyId"] = keyId }.ToJsonString()));
            transaction.Commit();
            return origin;
        }
    }

    /// <summary>Removes a pinned key at once; false when it is not pinned or removed already.</summary>
    public bool Unpin(string keyId, AuditActor actor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentNullException.ThrowIfNull(actor);
        lock (PlatformDatabase.Gate(connection))
        {
            using var transaction = PlatformDatabase.BeginShared(connection);
            var trust = new PromotionTrust(connection, clock);
            var normalized = "sha256:" + Fingerprint(keyId);
            var origin = trust.OriginOf(normalized);
            if (origin is null || !trust.Unpin(normalized))
            {
                return false;
            }

            trail.Append(new AuditEntry(actor.Kind, actor.Id, actor.Label, "promotion.origin_unpin", "promotion_origin", origin.Id, origin.Name, null, actor.Source, "allowed",
                null, new JsonObject { ["keyId"] = normalized }.ToJsonString()));
            transaction.Commit();
            return true;
        }
    }

    /// <summary>A fingerprint as the administrator types it, compared without the prefix <c>sha256:</c>, spaces
    /// or case (ADR-010, rules).</summary>
    public static string Fingerprint(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Trim();
        if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }

        return new string([.. trimmed.Where(c => !char.IsWhiteSpace(c) && c != ':').Select(char.ToLowerInvariant)]);
    }
}
