# Retired automated EF migration execution

Retired 2026-12-03 by owner direction. These files are historical reference only, not build inputs or an active database job catalog. Project files, Dockerfile and job catalog have a `.disabled` suffix intentionally. No changes were made to database schemas, existing images, credentials, or deployments. The original source and full history are available at commit `71883d0de479ad22bea57d9e87bc96bf074796a0`.

CloudStorage retains EF models, migration definitions and snapshots, and active offline schema/model-drift and semantic runtime connection tests. The active tests reference LagoVista.Relational directly. Automated image publication/status/apply workflow is abandoned; do not invoke old database migration tools on the basis of this archive. Future schema changes are a separate engineering decision.
