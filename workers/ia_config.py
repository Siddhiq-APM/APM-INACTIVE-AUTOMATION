"""Shared constants for the APM Inactive Automation workers."""
WORKER_PORTS = tuple(9323 + i for i in range(10))
ENV_PREFIX = "APM_IA_"
TN_HOST = "stavlts.tn.gov.in"
