using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>What a commit did, for the metrics: rows saved, and writes dropped at the commit.</summary>
    internal readonly record struct RefCommitCounts(int Refs, int Mappings, int Relationships, int UnresolvedMappings, int UnresolvedRelationships, int OverLimitRefs, int OverLimitMappings)
    {
        public static RefCommitCounts None => default;
    }

    /// <summary>
    /// Saves a run's buffered writes (decision 1) inside the transaction that writes the run's outcome, after its claim update succeeded. Every row carries the
    /// instance's tenant. The reference rows it touches are locked first (<c>FOR UPDATE</c>, in id order) so an admin's Declared mapping and this commit take turns;
    /// the mapping and evidence rows it reads are locked the same way, so the purge (which skips locked rows) can't delete one between the read and the update.
    /// It only touches this module's tables.
    /// </summary>
    internal static class RefCommit
    {
        public static async Task<RefCommitCounts> WriteAsync(IntegrationsDbContext db, IntegrationInstance instance, SinkBatch batch, ResolvedEntities resolved, IntegrationsOptions options,
            DateTimeOffset now, CancellationToken ct)
        {
            if (batch.IsEmpty)
            {
                return RefCommitCounts.None;
            }
            var tenantId = instance.TenantId;
            var instanceId = instance.Id;
            var window = TimeSpan.FromTicks(Math.Max(options.RefStaleAfter.Ticks, 3 * TimeSpan.FromSeconds(instance.IntervalSeconds).Ticks));
            var staleAt = now + window;

            // The references the batch names, by key: the ones it reports and the ones its mappings point at.
            var keys = batch.Refs.Select(r => (r.Kind, r.ExternalId)).Concat(batch.Mappings.Select(m => (m.Kind, m.ExternalId))).Distinct().ToList();
            var kinds = keys.Select(k => k.Kind).Distinct().ToArray();
            var externalIds = keys.Select(k => k.ExternalId).Distinct().ToArray();
            var existing = keys.Count == 0 ? [] : await db.ExternalRefs.FromSql(
                $"SELECT * FROM integrations.external_refs WHERE instance_id = {instanceId} AND kind = ANY({kinds}) AND external_id = ANY({externalIds}) ORDER BY id FOR UPDATE").ToListAsync(ct);
            var byKey = existing.ToDictionary(r => (r.Kind, r.ExternalId));
            var dropped = new HashSet<(string, string)>();

            // References.
            var refsSaved = 0;
            var overLimitRefs = 0;
            if (batch.Refs.Count > 0)
            {
                var total = await db.ExternalRefs.CountAsync(r => r.InstanceId == instanceId, ct);
                foreach (var input in batch.Refs)
                {
                    var attributes = input.Attributes.Count == 0 ? "{}" : IntegrationJson.Canonical(JsonSerializer.SerializeToElement(input.Attributes));
                    if (byKey.TryGetValue((input.Kind, input.ExternalId), out var row))
                    {
                        if (row.DisplayName != input.DisplayName || IntegrationJson.Canonical(row.Attributes) != attributes)
                        {
                            row.DisplayName = input.DisplayName;
                            row.Attributes = attributes;
                            row.RowVersion++;
                        }
                        row.LastSeen = now;
                        row.StaleAt = staleAt;
                    }
                    else if (total >= options.MaxRefsPerInstance)
                    {
                        dropped.Add((input.Kind, input.ExternalId));
                        overLimitRefs++;
                        continue;
                    }
                    else
                    {
                        total++;
                        row = new ExternalRef
                        {
                            TenantId = tenantId, InstanceId = instanceId, Kind = input.Kind, ExternalId = input.ExternalId, DisplayName = input.DisplayName,
                            Attributes = attributes, FirstSeen = now, LastSeen = now, StaleAt = staleAt,
                        };
                        db.ExternalRefs.Add(row);
                        byKey[(input.Kind, input.ExternalId)] = row;
                    }
                    refsSaved++;
                }
            }

            // Mappings: the reference and the subject must both exist; an unresolved one is dropped.
            var mappingsSaved = 0;
            var unresolvedMappings = 0;
            var overLimitMappings = 0;
            if (batch.Mappings.Count > 0)
            {
                var refIds = existing.Select(r => r.Id).ToList();
                // Locked like the references (in id order): the purge skips a locked row, so it can't delete one between this read and the update.
                var refIdArray = refIds.ToArray();
                var rows = refIds.Count == 0 ? [] : await db.Mappings.FromSql(
                    $"SELECT * FROM integrations.entity_mappings WHERE external_ref_id = ANY({refIdArray}) AND (basis <> 'Declared' OR superseded_at IS NULL) ORDER BY id FOR UPDATE").ToListAsync(ct);
                var declared = rows.Where(m => m.Basis == StoredBasis.Declared && m.SupersededAt == null).ToDictionary(m => (m.ExternalRefId, m.SubjectType), m => m.SubjectId);
                var plugin = rows.Where(m => m.Basis != StoredBasis.Declared).GroupBy(m => (m.ExternalRefId, m.SubjectType, m.SubjectId, m.Basis)).ToDictionary(g => g.Key, g => g.First());
                foreach (var input in batch.Mappings)
                {
                    if (dropped.Contains((input.Kind, input.ExternalId)))
                    {
                        overLimitMappings++;
                        continue;
                    }
                    if (!byKey.TryGetValue((input.Kind, input.ExternalId), out var owner) || !resolved.TryGet(input.Subject, out var subjectId))
                    {
                        unresolvedMappings++;
                        continue;
                    }
                    var type = Enum.Parse<MappingSubject>(input.Subject.Kind.ToString());
                    var basis = Enum.Parse<StoredBasis>(input.Basis.ToString());
                    var key = (owner.Id, type, subjectId, basis);
                    if (plugin.TryGetValue(key, out var mapping))
                    {
                        if (mapping.Evidence != input.Evidence || mapping.Confidence != input.Confidence)
                        {
                            mapping.Evidence = input.Evidence;
                            mapping.Confidence = input.Confidence;
                            Touch(owner);
                        }
                        mapping.LastSeen = now;
                    }
                    else
                    {
                        // An active Declared mapping of the type to another subject keeps this one superseded (it is still reported, and comes back with the Declared one gone).
                        var superseded = declared.TryGetValue((owner.Id, type), out var declaredSubject) && declaredSubject != subjectId;
                        mapping = new EntityMapping
                        {
                            TenantId = tenantId, ExternalRefId = owner.Id, SubjectType = type, SubjectId = subjectId, Basis = basis, Confidence = input.Confidence,
                            Evidence = input.Evidence, CreatedBy = instance.PluginKey, FirstSeen = now, LastSeen = now, SupersededAt = superseded ? now : null,
                        };
                        db.Mappings.Add(mapping);
                        plugin[key] = mapping;
                        Touch(owner);
                    }
                    mappingsSaved++;
                }
            }

            // Relationship evidence.
            var relationshipsSaved = 0;
            var unresolvedRelationships = 0;
            if (batch.Relationships.Count > 0)
            {
                var sourceIds = batch.Relationships.Select(r => resolved.TryGet(r.Source, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
                var sourceIdArray = sourceIds.ToArray();
                var edges = sourceIds.Count == 0 ? [] : await db.Relationships.FromSql(
                    $"SELECT * FROM integrations.relationship_evidence WHERE instance_id = {instanceId} AND source_service_id = ANY({sourceIdArray}) ORDER BY id FOR UPDATE").ToListAsync(ct);
                var byEdge = edges.GroupBy(r => (r.SourceServiceId, r.Relation, r.TargetServiceId, r.TargetResourceId, r.EnvironmentId)).ToDictionary(g => g.Key, g => g.First());
                foreach (var input in batch.Relationships)
                {
                    Guid? environmentId = null;
                    if (input.Environment is not null)
                    {
                        environmentId = resolved.Environment(input.Environment);
                        if (environmentId is null)
                        {
                            unresolvedRelationships++;
                            continue;
                        }
                    }
                    if (!resolved.TryGet(input.Source, out var source) || !resolved.TryGet(input.Target, out var target))
                    {
                        unresolvedRelationships++;
                        continue;
                    }
                    Guid? targetService = input.Target.Kind == CoreEntityKind.Service ? target : null;
                    Guid? targetResource = input.Target.Kind == CoreEntityKind.Resource ? target : null;
                    var key = (source, input.Relation, targetService, targetResource, environmentId);
                    if (byEdge.TryGetValue(key, out var edge))
                    {
                        edge.Evidence = input.Evidence;
                        edge.LastSeen = now;
                        edge.StaleAt = staleAt;
                    }
                    else
                    {
                        edge = new RelationshipEvidence
                        {
                            TenantId = tenantId, InstanceId = instanceId, SourceServiceId = source, Relation = input.Relation, TargetServiceId = targetService,
                            TargetResourceId = targetResource, EnvironmentId = environmentId, Evidence = input.Evidence, FirstSeen = now, LastSeen = now, StaleAt = staleAt,
                        };
                        db.Relationships.Add(edge);
                        byEdge[key] = edge;
                    }
                    relationshipsSaved++;
                }
            }

            await db.SaveChangesAsync(ct);
            return new RefCommitCounts(refsSaved, mappingsSaved, relationshipsSaved, unresolvedMappings, unresolvedRelationships, overLimitRefs, overLimitMappings);
        }

        /// <summary>The reference's set of mappings changed: the tag an admin holds is out of date.</summary>
        private static void Touch(ExternalRef row)
        {
            row.RowVersion++;
        }
    }
}
