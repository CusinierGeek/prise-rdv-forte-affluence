# Déploiement Azure (cible)

Le dépôt tourne en local sans compte Azure. Voici la cible de production et la configuration qui change. Ce déploiement n'a pas encore été exécuté.

```mermaid
flowchart TB
    FD[Azure Front Door + WAF<br/>limite de débit à la périphérie] --> WEB[Container App : web<br/>Next.js 16]
    WEB --> API[Container App : api<br/>.NET 10, min 2 réplicas<br/>règle cron KEDA : pré-chauffe avant l'envoi]
    API --> PG[(Azure Database for PostgreSQL<br/>serveur flexible + PgBouncer)]
    WK[Container App : worker<br/>KEDA : longueur de la file] --> PG
    WK --> SB[[Service Bus Standard<br/>file « integrations »<br/>sessions + doublons + DLQ]]
    WK --> GRAPH[Microsoft Graph<br/>app Entra multi-locataire]
    WK --> ACS[Azure Communication Services<br/>courriel]
    GRAPH -- webhooks --> FD
    KV[Key Vault<br/>clé HMAC des liens] -.-> API
    KV -.-> WK
    APPI[Application Insights<br/>OpenTelemetry] -.-> API
    APPI -.-> WK
```

| Ressource | Pourquoi ce choix |
|---|---|
| **Container Apps** (web, api, worker) | Mise à l'échelle par KEDA (HTTP, longueur de file Service Bus, **cron** pour pré-chauffer avant un envoi connu), pas de démarrage à froid si `minReplicas ≥ 1`, le même conteneur en local et en production. Azure Functions Flex Consumption serait viable pour le worker, mais un modèle d'hébergement unique simplifie l'exploitation. |
| **PostgreSQL serveur flexible** | Voir [D4](decisions.md#d4-postgresql). Avec PgBouncer intégré, des dizaines de réplicas d'API ne saturent pas `max_connections`. |
| **Service Bus Standard** | Les sessions, la détection des doublons, les messages planifiés et les lettres mortes sont inclus dans le palier Standard. Le palier Premium se justifie pour l'isolation réseau (VNet) ou un débit garanti. |
| **Identité managée** partout | Aucun secret de connexion : `FullyQualifiedNamespace` + `DefaultAzureCredential` pour Service Bus, authentification Entra pour PostgreSQL. |
| **Key Vault** | La clé HMAC des liens, avec rotation grâce au préfixe de version du jeton. |
| **Application Entra multi-locataire** | Permission application `Calendars.ReadWrite`, avec consentement administrateur dans chaque organisation cliente. La portée est restreinte aux boîtes des intervieweurs grâce au RBAC pour applications d'Exchange Online. |

## Configuration par rôle

| Clé | API | Worker |
|---|---|---|
| `Hosting:RunWorkers` | `false` | (sans objet) |
| `Messaging:Transport` | `ServiceBus` | `ServiceBus` |
| `Messaging:ServiceBus:FullyQualifiedNamespace` | `<nom>.servicebus.windows.net` | idem |
| `ConnectionStrings:Rentree` | PostgreSQL (authentification Entra) | idem |
| `Links:SigningKey` | référence Key Vault | référence Key Vault |
| `Demo:Enabled`, `Database:MigrateOnStartup` | `false` | (sans objet) |

Les migrations sont appliquées par le pipeline de déploiement (`dotnet ef migrations bundle`), jamais au démarrage en production.

## La file Service Bus

```bash
az servicebus queue create -g <rg> --namespace-name <ns> -n integrations \
  --enable-session true \
  --enable-duplicate-detection true --duplicate-detection-history-time-window PT10M \
  --max-delivery-count 6 \
  --default-message-time-to-live P7D
```

## Le jour de la rentrée

1. On sait à quelle heure les liens partent, puisque c'est nous qui les envoyons. Une règle **cron KEDA** monte l'API à N réplicas dix minutes avant, puis la laisse redescendre.
2. On surveille la latence p95 de réservation, le taux de 409, le retard de l'outbox (âge du plus vieux message non publié), la longueur de la file, les 429 Graph et les lettres mortes.
3. Une lettre morte n'empêche pas une réservation : la place du candidat est confirmée en base. Le message en lettre morte est rejoué après correction (idempotent).
