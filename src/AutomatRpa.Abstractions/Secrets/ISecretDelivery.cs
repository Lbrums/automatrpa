namespace AutomatRpa.Abstractions.Secrets;

/// <summary>One credential a step needs: the name the step type declares, the vault name the flow binds to it
/// (ADR-005), and the secret types the step accepts (step contract, DEC-89).</summary>
/// <param name="Name">The credential's name in the step-type manifest.</param>
/// <param name="SecretName">The name of the secret in the vault of the run's environment.</param>
/// <param name="Kinds">The <c>secrets.type</c> values the step accepts.</param>
public sealed record CredentialRequest(string Name, string SecretName, IReadOnlyList<string> Kinds);

/// <summary>What a step run asks the vault for before it is dispatched (RF-011).</summary>
/// <param name="RunId">The run.</param>
/// <param name="StepRunId">The step run.</param>
/// <param name="StepId">The step's id in the flow, for the audit record.</param>
/// <param name="EnvironmentId">The run's environment: secrets are separate per environment.</param>
/// <param name="FlowId">The run's flow, checked against each secret's authorized flows (CA-011.3).</param>
/// <param name="Credentials">Only the credentials the step type declares and the flow binds (CA-004.7).</param>
public sealed record SecretDeliveryRequest(
    string RunId, string StepRunId, string StepId, string EnvironmentId, string FlowId, IReadOnlyList<CredentialRequest> Credentials);

/// <summary>A credential released for a dispatch.</summary>
/// <param name="Name">The name the step declares.</param>
/// <param name="Kind">The secret's type.</param>
/// <param name="Value">The value, a JSON object in the step contract encoding, in a pinned array that the caller
/// zeroes with <c>CryptographicOperations.ZeroMemory</c> right after copying it into the dispatch.</param>
public sealed record DeliveredCredential(string Name, string Kind, byte[] Value);

/// <summary>Why a step run gets no credentials and fails before any attempt (CA-011.3).</summary>
/// <param name="Category">The RF-003 failure category: <c>permanent</c> for a configuration the step cannot fix
/// by trying again, <c>internal</c> when the vault itself failed.</param>
/// <param name="Code">A stable code: <c>secret_not_found</c>, <c>secret_not_authorized</c>,
/// <c>secret_kind_not_accepted</c>, <c>vault_unavailable</c> or <c>secret_unreadable</c>.</param>
/// <param name="Credential">The credential that was refused. Never a value.</param>
public sealed record SecretRefusal(string Category, string Code, string Credential);

/// <summary>Either every credential of the request, or the refusal of the first one that cannot be delivered.
/// Nothing is delivered when one is refused.</summary>
/// <param name="Credentials">The released credentials; empty when refused.</param>
/// <param name="Refusal">The refusal, or null.</param>
public sealed record SecretDeliveryResult(IReadOnlyList<DeliveredCredential> Credentials, SecretRefusal? Refusal)
{
    /// <summary>Zeroes every released value. Call it once the values are copied into the dispatch, or when
    /// the dispatch is not sent.</summary>
    public void Wipe()
    {
        foreach (var credential in Credentials)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(credential.Value);
        }
    }
}

/// <summary>Releases the secrets a step run may receive, owned by the vault module (RF-011). Each release, and
/// each refusal, is written to the audit trail without the value (CA-011.6). The value goes only into the
/// dispatch, which carries it to the agent and from there over the step's stdin (ADR-007 Part 2).</summary>
public interface ISecretDelivery
{
    /// <summary>Checks and releases the credentials of <paramref name="request"/>.</summary>
    SecretDeliveryResult Deliver(SecretDeliveryRequest request);
}
