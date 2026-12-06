using Juice.Observability.Api.Evidence;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Assessments
{
    /// <summary>
    /// The writer of one registered producer type. It holds the module, producer and kind from composition and compares the assessment with them,
    /// never with anything the request names, so a module can't write as another one. Refusals come in the documented order; nothing is stored on one.
    /// </summary>
    internal sealed class AssessmentWriter<TProducer>(AssessmentProducerBinding binding, IAssessmentStore store, IEvidenceResolver resolver) : IAssessmentWriter<TProducer> where TProducer : class
    {
        public async Task<AssessmentWriteResult> WriteAsync(Guid tenantId, Assessment assessment, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(assessment);
            if (assessment.Producer != binding.Producer || assessment.ProducerKind != binding.Kind)
            {
                return Refuse("producer");
            }
            if (!Enum.IsDefined(assessment.Target) || !await store.SubjectExistsAsync(tenantId, assessment.Target, assessment.SubjectId, ct))
            {
                return Refuse("subject");
            }
            if (AssessmentRules.TextRefused(assessment))
            {
                return Refuse("text");
            }
            var claims = assessment.Claims.Concat(assessment.Actions).ToList();
            if (claims.Any(c => c.Evidence.Count == 0))
            {
                return Refuse("uncited");
            }
            var refs = claims.SelectMany(c => c.Evidence).Distinct().ToList();
            // One spelling per record: what is stored is what the resolver answers for, so a ref can't be kept in a form that never matches.
            if (refs.Any(r => !EvidenceRefs.TryCanonical(r.Kind, r.Id, out var canonical) || canonical != r))
            {
                return Refuse("unresolvable-ref");
            }
            var resolved = await resolver.ResolveAsync(tenantId, refs, ct);
            if (refs.Any(r => !resolved.TryGetValue(r, out var found) || found.State != EvidenceResolution.Found))
            {
                return Refuse("unresolvable-ref");
            }
            if (AssessmentRules.KindRefused(assessment, binding.Kind))
            {
                return Refuse("claim-kind");
            }
            if (!await store.SaveAsync(tenantId, assessment, ct))
            {
                return Refuse("subject");
            }
            return new AssessmentWriteResult(AssessmentWriteStatus.Stored, null);
        }

        private static AssessmentWriteResult Refuse(string reason) => new(AssessmentWriteStatus.Refused, reason);
    }

    /// <summary>The checks on an assessment that need no database. Each returns true for a breach.</summary>
    internal static class AssessmentRules
    {
        public const int MaxText = 512, MaxLine = 256, MaxClaims = 20, MaxActions = 10, MaxVerification = 10, MaxRefs = 20, MaxKey = 128, MaxVersion = 64;

        private static readonly string[] Levels = ["low", "medium", "high"];

        public static bool TextRefused(Assessment a)
            => Bad(a.Key, MaxKey) || Bad(a.ProducerVersion, MaxVersion) || Bad(a.Finding, MaxText) || Bad(a.Impact, MaxText, optional: true) || Bad(a.ConfidenceBasis, MaxText)
                || !Levels.Contains(a.ConfidenceLevel)
                || a.Claims.Count > MaxClaims || a.Actions.Count > MaxActions || a.Verification.Count > MaxVerification
                || a.Verification.Any(v => Bad(v, MaxLine))
                || a.Claims.Concat(a.Actions).Any(Claim);

        private static bool Claim(AssessmentClaim c)
            => Bad(c.Text, MaxText) || Bad(c.Gap, MaxText, optional: true) || c.Evidence.Count > MaxRefs
                || c.Confidence is { } x && !(x >= 0 && x <= 1)
                || c.Evidence.Any(r => r is null || Bad(r.Kind, 32) || Bad(r.Id, 512));

        /// <summary>Empty, too long, or holding a control or bidirectional-control character.</summary>
        private static bool Bad(string? value, int max, bool optional = false)
            => value is null ? !optional : value.Length == 0 || value.Length > max || value.Any(c => char.IsControl(c) || IsBidi(c));

        private static bool IsBidi(char c) => c is '؜' or '‎' or '‏' or (>= '‪' and <= '‮') or (>= '⁦' and <= '⁩');

        /// <summary>Confirmed comes only from a person; an ai producer states hypotheses and correlations; claims are findings and actions are recommendations.</summary>
        public static bool KindRefused(Assessment a, string producerKind)
            => a.Claims.Any(c => c.Kind is ClaimKind.Confirmed or ClaimKind.Recommended
                    || producerKind == "ai" && c.Kind is not (ClaimKind.Hypothesis or ClaimKind.Correlated))
                || a.Actions.Any(c => c.Kind != ClaimKind.Recommended);
    }
}
