DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'integrations') THEN
        CREATE SCHEMA integrations;
    END IF;
END $EF$;
CREATE TABLE IF NOT EXISTS integrations.__ef_migrations_history (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_history" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
        IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'integrations') THEN
            CREATE SCHEMA integrations;
        END IF;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
    CREATE TABLE integrations.integration_instances (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        plugin_key character varying(64) NOT NULL,
        name character varying(64) NOT NULL,
        name_key character varying(64) GENERATED ALWAYS AS (lower(name)) STORED NOT NULL,
        config jsonb NOT NULL,
        config_version integer NOT NULL,
        secret_refs jsonb NOT NULL,
        scope jsonb NOT NULL,
        interval_seconds integer NOT NULL,
        state character varying(20) NOT NULL,
        state_reason character varying(500),
        validated_hash character varying(64),
        last_validation jsonb,
        last_success_at timestamp with time zone,
        last_run_at timestamp with time zone,
        next_run_at timestamp with time zone,
        run_token uuid,
        consecutive_failures integer NOT NULL,
        last_outcome character varying(20),
        last_failure character varying(20),
        last_failure_detail character varying(500),
        version integer NOT NULL,
        created_by character varying(256) NOT NULL,
        created_at timestamp with time zone NOT NULL,
        updated_by character varying(256) NOT NULL,
        updated_at timestamp with time zone NOT NULL,
        CONSTRAINT pk_integration_instances PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
    CREATE TABLE integrations.integration_checkpoints (
        instance_id uuid NOT NULL,
        stream character varying(64) NOT NULL,
        watermark timestamp with time zone NOT NULL,
        cursor character varying(1024),
        updated_at timestamp with time zone NOT NULL,
        CONSTRAINT pk_integration_checkpoints PRIMARY KEY (instance_id, stream),
        CONSTRAINT fk_integration_checkpoints_integration_instances_instance_id FOREIGN KEY (instance_id) REFERENCES integrations.integration_instances (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
    CREATE INDEX ix_integration_instances_state_next_run_at ON integrations.integration_instances (state, next_run_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
    CREATE UNIQUE INDEX ix_integration_instances_tenant_id_name_key ON integrations.integration_instances (tenant_id, name_key);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128171744_IntegrationsInitial') THEN
    INSERT INTO integrations.__ef_migrations_history ("MigrationId", "ProductVersion")
    VALUES ('20261128171744_IntegrationsInitial', '10.0.16');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128230314_IntegrationsRowVersion') THEN
    ALTER TABLE integrations.integration_instances ADD row_version integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128230314_IntegrationsRowVersion') THEN
    INSERT INTO integrations.__ef_migrations_history ("MigrationId", "ProductVersion")
    VALUES ('20261128230314_IntegrationsRowVersion', '10.0.16');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE TABLE integrations.external_refs (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        instance_id uuid NOT NULL,
        kind character varying(64) NOT NULL,
        external_id character varying(256) NOT NULL,
        display_name character varying(256) NOT NULL,
        attributes jsonb NOT NULL,
        first_seen timestamp with time zone NOT NULL,
        last_seen timestamp with time zone NOT NULL,
        stale_at timestamp with time zone NOT NULL,
        row_version integer NOT NULL,
        CONSTRAINT pk_external_refs PRIMARY KEY (id),
        CONSTRAINT fk_external_refs_integration_instances_instance_id FOREIGN KEY (instance_id) REFERENCES integrations.integration_instances (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE TABLE integrations.relationship_evidence (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        instance_id uuid NOT NULL,
        source_service_id uuid NOT NULL,
        relation character varying(20) NOT NULL,
        target_service_id uuid,
        target_resource_id uuid,
        environment_id uuid,
        evidence character varying(256) NOT NULL,
        first_seen timestamp with time zone NOT NULL,
        last_seen timestamp with time zone NOT NULL,
        stale_at timestamp with time zone NOT NULL,
        CONSTRAINT pk_relationship_evidence PRIMARY KEY (id),
        CONSTRAINT ck_relationship_evidence_one_target CHECK ((target_service_id IS NULL) <> (target_resource_id IS NULL)),
        CONSTRAINT fk_relationship_evidence_integration_instances_instance_id FOREIGN KEY (instance_id) REFERENCES integrations.integration_instances (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE TABLE integrations.entity_mappings (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        external_ref_id uuid NOT NULL,
        subject_type character varying(20) NOT NULL,
        subject_id uuid NOT NULL,
        basis character varying(20) NOT NULL,
        confidence real NOT NULL,
        evidence character varying(256) NOT NULL,
        created_by character varying(256) NOT NULL,
        first_seen timestamp with time zone NOT NULL,
        last_seen timestamp with time zone NOT NULL,
        superseded_at timestamp with time zone,
        CONSTRAINT pk_entity_mappings PRIMARY KEY (id),
        CONSTRAINT fk_entity_mappings_external_refs_external_ref_id FOREIGN KEY (external_ref_id) REFERENCES integrations.external_refs (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE UNIQUE INDEX ix_entity_mappings_ref_subject_basis_active ON integrations.entity_mappings (external_ref_id, subject_type, subject_id, basis) WHERE superseded_at IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE UNIQUE INDEX ix_entity_mappings_ref_subject_type_declared ON integrations.entity_mappings (external_ref_id, subject_type) WHERE basis = 'Declared' AND superseded_at IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE INDEX ix_entity_mappings_subject_active ON integrations.entity_mappings (tenant_id, subject_type, subject_id) WHERE superseded_at IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE UNIQUE INDEX ix_external_refs_instance_kind_external_id ON integrations.external_refs (instance_id, kind, external_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE INDEX ix_external_refs_tenant_id_stale_at ON integrations.external_refs (tenant_id, stale_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE UNIQUE INDEX ix_relationship_evidence_edge ON integrations.relationship_evidence (instance_id, source_service_id, relation, target_service_id, target_resource_id, environment_id) NULLS NOT DISTINCT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    CREATE INDEX ix_relationship_evidence_tenant_id_stale_at ON integrations.relationship_evidence (tenant_id, stale_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261128232526_IntegrationsRefsMappings') THEN
    INSERT INTO integrations.__ef_migrations_history ("MigrationId", "ProductVersion")
    VALUES ('20261128232526_IntegrationsRefsMappings', '10.0.16');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129001216_IntegrationsRefSweepIndexes') THEN
    CREATE INDEX ix_relationship_evidence_stale_at ON integrations.relationship_evidence (stale_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129001216_IntegrationsRefSweepIndexes') THEN
    CREATE INDEX ix_external_refs_stale_at ON integrations.external_refs (stale_at);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129001216_IntegrationsRefSweepIndexes') THEN
    CREATE INDEX ix_entity_mappings_superseded_at ON integrations.entity_mappings (superseded_at) WHERE superseded_at IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129001216_IntegrationsRefSweepIndexes') THEN
    INSERT INTO integrations.__ef_migrations_history ("MigrationId", "ProductVersion")
    VALUES ('20261129001216_IntegrationsRefSweepIndexes', '10.0.16');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129050913_IntegrationsDestinations') THEN
    ALTER TABLE integrations.integration_instances ADD destinations jsonb NOT NULL DEFAULT ('[]'::jsonb);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM integrations.__ef_migrations_history WHERE "MigrationId" = '20261129050913_IntegrationsDestinations') THEN
    INSERT INTO integrations.__ef_migrations_history ("MigrationId", "ProductVersion")
    VALUES ('20261129050913_IntegrationsDestinations', '10.0.16');
    END IF;
END $EF$;
COMMIT;

