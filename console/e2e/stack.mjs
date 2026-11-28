// Where the stack under test is. Defaults are the shared local stack (deploy/local on this machine's usual ports); deploy/local/e2e/run-all.sh
// points every journey at an isolated stack of its own with these variables, so nothing here is hard-coded to 5180, 8080 or 4318:
//   JUICE_STACK_DEPLOY          the folder holding .env, secrets/ and docker-compose.yml of the stack (default deploy/local)
//   KEYCLOAK                    Keycloak's public address (default http://localhost:8080)
//   BASE                        the Console and API (each journey has its own default, http://localhost:5180)
//   JUICE_STACK_API_PORT        the same as a port, for journeys that build an address from the host (ip-signin)
//   JUICE_STACK_COLLECTOR_PORT / JUICE_STACK_TEST_COLLECTOR_PORT   the Collector's OTLP HTTP port, and the test Collector's (default 4318, 14318)
//   JUICE_STACK_GRAFANA_PORT    Grafana (default 3000)
import { fileURLToPath } from 'node:url';
import { pathToFileURL } from 'node:url';
import { resolve } from 'node:path';

const configured = process.env.JUICE_STACK_DEPLOY ? resolve(process.env.JUICE_STACK_DEPLOY) : null;

/** The stack's folder with a trailing separator (string paths: `localDir + '.env'`). */
export const localDir = configured ? `${configured}/` : fileURLToPath(new URL('../../deploy/local/', import.meta.url));
/** The same without the trailing separator. */
export const localPath = localDir.replace(/[\\/]$/, '');
/** The stack's folder as a file URL, with a trailing slash (`new URL('.env', localUrl)`). */
export const localUrl = configured ? new URL(`${pathToFileURL(configured).href}/`) : new URL('../../deploy/local/', import.meta.url);

export const keycloakUrl = (process.env.KEYCLOAK ?? 'http://localhost:8080').replace(/\/$/, '');
export const apiPort = Number(process.env.JUICE_STACK_API_PORT ?? 5180);
export const collectorPort = Number(process.env.JUICE_STACK_COLLECTOR_PORT ?? 4318);
export const testCollectorPort = Number(process.env.JUICE_STACK_TEST_COLLECTOR_PORT ?? 14318);
export const grafanaPort = Number(process.env.JUICE_STACK_GRAFANA_PORT ?? 3000);
