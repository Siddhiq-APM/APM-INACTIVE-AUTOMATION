"""Shared constants for the APM Inactive Automation workers."""
MAX_WORKERS = 15  # matches Workers.Max in Models.cs
WORKER_PORTS = tuple(9323 + i for i in range(MAX_WORKERS))
ENV_PREFIX = "APM_IA_"
TN_HOST = "stavlts.tn.gov.in"
