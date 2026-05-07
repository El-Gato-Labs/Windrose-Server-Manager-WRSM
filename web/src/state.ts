export type DependencyHealth = {
  status: string;
  version?: string;
};

export function classifyDependency(health: DependencyHealth): 'healthy' | 'degraded' {
  return ['ok', 'healthy', 'running'].includes(health.status.toLowerCase()) ? 'healthy' : 'degraded';
}
