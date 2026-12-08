# Mille candidats, la même minute

> **Le scénario.** Une organisation doit rencontrer des milliers de candidats à la rentrée. À 9 h, mille d'entre eux reçoivent un lien pour réserver leur entrevue et cliquent dans la même minute, pendant que les intervieweurs ajoutent leurs propres rencontres dans Outlook. Trois règles : *une plage ne se donne qu'une fois, l'invitation Teams ne part qu'une fois, et l'agenda Exchange a le dernier mot.* Et une question : *qu'est-ce qui casse en premier quand mille candidats deviennent dix mille ?*

**En une phrase :** la place se réserve en **une instruction SQL qui n'attend jamais de verrou** (`UPDATE … FOR NO KEY UPDATE SKIP LOCKED`). L'invitation Teams part **après**, une seule fois, par une **outbox transactionnelle** et des **sessions Azure Service Bus par intervieweur**. **Exchange reste la source de vérité** : notre base n'est qu'un cache des disponibilités.

| | |
|---|---|
| **Back-end** | .NET 10 (LTS), API minimale ASP.NET Core, EF Core 10, PostgreSQL 17 |
| **Intégrations** | Azure Service Bus (sessions, doublons, lettres mortes) ; Microsoft Graph (Exchange, Teams) et courriels **simulés**, avec pannes réalistes |
| **Front-end** | Next.js 16 (App Router, Server Components, Server Actions), React 19, TypeScript |
| **Preuves** | 21 tests d'intégration sur un vrai PostgreSQL (Testcontainers) ; tests de charge de 1 000 et **10 000** candidats, avec pannes Graph et rencontres Outlook en pleine rafale |

---

## 1. Les trois exigences, et le piège caché dans chacune

| Exigence | Le piège | Ma réponse | Prouvé par |
|---|---|---|---|
| **Une plage ne se donne qu'une fois** | Facile avec un verrou. Mais quand mille personnes visent la même plage, *tout le monde attend*. L'effet de foule rend le système inutilisable même s'il reste correct (ma 1re version : **72 réservations sur 720**). | Réserver **une heure**, pas un intervieweur : le serveur attribue une plage libre avec `SKIP LOCKED`. Option « première place libre ». `CHECK (BookedCount <= Capacity)` en dernier rempart. | `BookingConcurrencyTests`, tests de charge |
| **L'invitation Teams ne part qu'une fois** | La livraison de messages est « au moins une fois ». Pire cas, la **réponse perdue** : Graph a créé l'événement et envoyé l'invitation, mais la réponse HTTP n'arrive jamais, et un nouvel essai naïf envoie une 2e invitation. Autre piège : une réattribution qui invite le nouvel intervieweur *avant* d'avoir annulé l'ancien, et le candidat se retrouve avec deux invitations valides. | Clé de réservation en **propriété étendue Exchange**. On **cherche avant de créer** ; `transactionId` Graph en second garde-fou. Ordre garanti par session. La nouvelle invitation est **chaînée après** l'annulation de l'ancienne. | `Lost_response_after_creation_the_retry_does_not_resend_the_invitation`, `Message_delivered_several_times_in_parallel_single_invitation`, chaos avec 5 % de réponses perdues : **0 doublon** |
| **L'agenda Exchange a le dernier mot** | Si la base décide, Exchange n'a pas le dernier mot. L'intervieweur peut se bloquer **entre** la réservation et l'invitation, avant même que le webhook n'arrive. Il peut aussi **supprimer l'entrevue elle-même** dans Outlook. Et les webhooks se perdent. | Pas de règle « le candidat gagne ». **Revérification de l'agenda juste avant d'inviter.** Webhooks, plus une réconciliation périodique. Une suppression par l'intervieweur est respectée. Chaque organisation choisit seulement *comment retomber sur ses pieds* : **réattribuer** à un collègue libre à la même heure, ou **demander** au candidat de choisir. | `OutlookSyncTests` (7 scénarios Outlook), rafale avec 100 rencontres Outlook |

Et la question **« ce qui casse à dix mille »**, a une réponse mesurée : voir le [§ 5](#5-dix-mille--ce-qui-casse-en-premier) et [`docs/dix-mille.md`](docs/dix-mille.md).

### Ce que les mesures ont changé à la conception

Ma première version réservait **une plage précise** (un intervieweur à une heure). Elle était correcte, sans aucune surréservation, mais **inutilisable** :

| Itération | Modèle | Réservés sur 720 | Abandons alors qu'il restait de la place |
|---|---|---|---|
| 1 | Le candidat choisit une plage (intervieweur + heure) | **72** | **928** |
| 2 | Le candidat choisit **une heure** ; le serveur attribue un intervieweur libre | 638 | 362 |
| 3 | + option « **Prendre la première place libre** » | **720** (campagne pleine) | **0** |

Ensuite, les tests de chaos ont révélé une **double invitation lors d'une réattribution** : la nouvelle invitation partait avant l'annulation de l'ancienne, car les deux intervieweurs ont des sessions différentes. La rafale de 10 000 a quant à elle révélé **53 interblocages**. Les deux sont corrigés et couverts par des tests.

---

## 2. Architecture

```mermaid
flowchart LR
    C[Candidat<br/>lien signé] --> W[Next.js 16<br/>Server Actions]
    W --> A[API .NET 10]
    A -- "1 transaction :<br/>UPDATE … SKIP LOCKED<br/>+ réservation + outbox" --> P[(PostgreSQL)]
    P -- outbox --> D[Répartiteur]
    D --> SB[[Service Bus<br/>1 session par intervieweur]]
    SB --> WK[Worker .NET]
    WK -- "1. chercher par clé<br/>2. revérifier l'agenda<br/>3. créer l'entrevue Teams" --> G[Exchange / Graph]
    G -- "invitation Teams<br/>(une seule)" --> C
    G -- "webhook : rencontre ajoutée,<br/>entrevue supprimée" --> A
    R[Réconciliation] -.-> SB
```

### 2.1 Réserver : une instruction, aucune attente de verrou

```sql
UPDATE "Slots" SET "BookedCount" = "BookedCount" + 1
WHERE "Id" = (
    SELECT "Id" FROM "Slots"
    WHERE "TenantId" = @tenant AND "CampaignId" = @campaign AND "StartsAt" = @heure
      AND "Status" = 0 AND "BookedCount" < "Capacity"
    ORDER BY "BookedCount", "Id" LIMIT 1
    FOR NO KEY UPDATE SKIP LOCKED)     -- chaque transaction prend une ligne DIFFÉRENTE, sans attendre
RETURNING "Id", "InterviewerId", "StartsAt", "EndsAt";
```

- Dans la même transaction : la réservation et deux messages d'outbox (créer l'entrevue, envoyer l'accusé de réception).
- **Idempotence :** index unique partiel `(locataire, campagne, candidat) WHERE Confirmed`. Un double-clic ou un onglet rouvert renvoie la réservation existante.
- **Deux pièges de `SKIP LOCKED`, trouvés par les tests :**
  1. Une ligne sautée n'est pas forcément prise (rollback en cours, plage de groupe), et le candidat recevait « complet » à tort. Correction : réessayer brièvement tant que l'état validé montre de la place.
  2. Ma première correction réessayait en mode *bloquant*, ce qui a donné **53 interblocages** à 10 000 clics simultanés. Correction finale : ne jamais bloquer, et faire une courte pause aléatoire entre deux essais. Résultat : **0 interblocage, par construction**.
- La liste des heures passe par un micro-cache de 2 s (`HybridCache`) : mille lectures coûtent une requête SQL. La réservation, elle, est toujours vérifiée en base.

→ [`BookingService.cs`](src/Rentree.Core/Bookings/BookingService.cs), [`SlotClaims.cs`](src/Rentree.Core/Bookings/SlotClaims.cs)

### 2.2 L'invitation Teams, exactement une fois

C'est Exchange qui envoie l'invitation quand on crée l'événement Teams dans l'agenda de l'intervieweur, avec le candidat comme participant. « Une seule invitation » veut donc dire « un seul événement valide par réservation ».

| Risque | Défense |
|---|---|
| Réservation validée mais message perdu, ou l'inverse | **Outbox transactionnelle** : le message est écrit dans la même transaction que la place |
| Message livré deux fois | Détection des doublons de Service Bus, et gestionnaire idempotent |
| **Réponse perdue** (événement créé, réponse jamais reçue) | Avant de créer : `GET …/events?$filter=singleValueExtendedProperties/any(…clé de réservation…)`. Si l'événement existe, on l'adopte. `transactionId` en second garde-fou |
| Deux créations en parallèle pour le même calendrier | **Session Service Bus par intervieweur** : un message à la fois |
| 429 de Graph | Message replanifié après `Retry-After`, sans bloquer la session |
| Annulation pendant la création | Même session : l'annulation passe toujours après la création |
| Réattribution : nouvelle invitation partie avant l'annulation de l'ancienne | La nouvelle invitation est mise en file **par** le gestionnaire d'annulation, une fois l'annulation faite |
| Message périmé (réservation réattribuée depuis) | Le message porte la plage visée. S'il ne correspond plus, il est ignoré |

Le courriel de la plateforme est un **accusé de réception** (« place retenue »), pas une invitation. La page du candidat affiche « Invitation Teams envoyée ✓ » quand l'entrevue existe dans Exchange.

→ [`Handlers.cs`](src/Rentree.Core/Calendar/Handlers.cs), [`FakeGraphCalendar.cs`](src/Rentree.Core/Calendar/FakeGraphCalendar.cs) (simule la latence, les 429 par boîte et les **réponses perdues**, et compte les invitations en double)

### 2.3 L'agenda Exchange a le dernier mot

| Situation | Comportement |
|---|---|
| L'intervieweur ajoute une rencontre dans Outlook | Webhook Graph : `clientState` vérifié, outbox, `202` en quelques millisecondes. Dans sa session, le miroir local est mis à jour, puis la fenêtre est **recalculée de façon idempotente**. Plage libre → bloquée. Plage réservée → résolution. |
| … **avant** le départ de l'invitation, quand le webhook n'est pas encore arrivé | Le worker **revérifie l'agenda juste avant d'inviter** et n'envoie rien chez un intervieweur occupé. |
| L'intervieweur **supprime l'entrevue** dans Outlook | Exchange a déjà prévenu le candidat. On respecte la décision : la plage n'est plus proposée et la réservation est résolue. |
| Webhook perdu, abonnement expiré | **Réconciliation** toutes les 15 min : même recalcul, même session. |
| Résolution (configurée par organisation) | `ReassignThenAsk` : un collègue libre à la même heure (annulation **puis** nouvelle invitation), sinon un nouveau lien envoyé au candidat. `AskCandidate` : on demande toujours au candidat. |

→ [`AvailabilitySync.cs`](src/Rentree.Core/Calendar/AvailabilitySync.cs), [`docs/architecture.md`](docs/architecture.md) (diagrammes de séquence)

---

## 3. Multi-locataire : mille organisations, un seul code

| Risque | Réponse |
|---|---|
| Fuite entre organisations | Le locataire vient **du lien signé (HMAC)**, jamais d'un paramètre. Les filtres EF **échouent fermés** : sans locataire, aucune ligne n'est visible. `TenantId` explicite dans le SQL brut. Tests dédiés. |
| Organisation bruyante | Limite de débit **par locataire**. Sessions Service Bus **par intervieweur** : une organisation qui crée 5 000 entrevues n'occupe que ses propres sessions. |
| « Chaque client veut sa règle » | La résolution des conflits, les couleurs, la langue et le budget de débit sont des **données**, pas des `if (client == …)`. |
| Calendriers de clients différents | Application Entra multi-locataire, consentement par organisation, portée limitée aux boîtes des intervieweurs (RBAC pour applications d'Exchange Online). |

---

## 4. Résultats à 1 000

Banc : **un seul conteneur de 4 vCPU** pour PostgreSQL, l'API (Release) et le générateur de charge. 720 places pour 1 000 candidats, donc 280 « complet » attendus. La foule vise lundi matin, prend une heure proposée en cas de conflit, puis « première place libre ».

| Scénario | Résultat | Réservation | Invitations Teams |
|---|---|---|---|
| **1 000 en 60 s** (réaliste) | 720 réservés, 0 conflit | p50 **7 ms** · p95 12 ms | à jour 0,1 s après la dernière réservation |
| **1 000 dans la même seconde** | 720/720 en 9,4 s, aucun abandon tant qu'il reste de la place | p50 1,9 s · p95 3,5 s | à jour 30 s plus tard (429 Graph absorbés) |
| **… avec 5 % de réponses Graph perdues** | 39 réponses perdues | | **720 invitations pour 720 réservations, 0 doublon** |
| **… avec 100 rencontres Outlook ajoutées pendant la rafale** | 549 confirmés, 171 à replanifier | | 0 doublon. La revérification a évité la plupart des invitations inutiles (seulement 25 envoyées puis annulées) |

Dans tous les scénarios : **0 surréservation, 0 candidat en double, 0 compteur faux, 0 invitation en double, 0 lettre morte.**

---

## 5. Dix mille : ce qui casse en premier

Mesuré sur le même banc, avec 120 intervieweurs et 7 200 places. Détail et correctifs : [`docs/dix-mille.md`](docs/dix-mille.md).

| | 10 000 en 60 s | 10 000 en 60 s, limite relevée | 10 000 dans la même seconde |
|---|---|---|---|
| Justesse (places, doublons, invitations) | ✔ 7 200/7 200 | ✔ | ✔ |
| Réservation p95 | **10,6 s** (27 565 réponses 429) | 645 ms | 20,7 s (17 280 conflits) |
| Invitations à jour après | 167 s | 131 s | 180 s |

**La justesse ne casse jamais. Ce qui casse, dans l'ordre :**
1. **Notre propre limite de débit**, combinée aux nouveaux essais des clients : une tempête de 429 alors que la base est au repos. Une protection dimensionnée pour 1 000 devient la panne à 10 000. → budget par campagne, recul exponentiel avec gigue, limite appliquée à la périphérie.
2. **L'effet de foule** : 2,4 requêtes de réservation par candidat pendant la rafale. → « première place libre » comme action principale, remplacements répartis au hasard, liens envoyés par vagues.
3. **Les verrous** : 53 interblocages avec un nouvel essai bloquant → conception sans attente, 0 interblocage.
4. **Le délai de l'invitation Teams** : il croît linéairement (3 minutes pour 7 200). Plus il est long, plus Exchange a d'occasions de contredire une réservation. → mise à l'échelle du worker, requêtes `$batch` Graph.
5. **Les limites d'envoi d'Exchange Online** (environ 30 messages/min et 10 000 destinataires/jour par boîte). Invisibles en test, elles bloqueraient **en premier** si l'organisateur était une boîte partagée du genre « recrutement@ ». C'est pourquoi l'organisateur est l'intervieweur.
6. Les connexions PostgreSQL lors de la mise à l'échelle horizontale (→ PgBouncer), puis les quotas d'envoi d'Azure Communication Services.

---

## 6. Choix et compromis

Détail dans [`docs/decisions.md`](docs/decisions.md).

- **.NET 10 plutôt que .NET 8 ou 11.** .NET 8 n'est plus supporté depuis le 10 novembre 2026. .NET 11 (STS) vient de sortir et l'écosystème suit encore (Npgsql 11 exige `net11.0`). .NET 10 est LTS jusqu'en novembre 2028.
- **PostgreSQL plutôt que Cosmos DB ou Redis.** Il faut une transaction ACID sur une ligne chaude, plus l'outbox dans la même transaction. Redis ajouterait un deuxième système à garder cohérent. Le patron se transpose à **Azure SQL** (`UPDLOCK, READPAST`).
- **Service Bus avec sessions plutôt que Storage Queues, Event Grid ou Event Hubs.** Seules les sessions donnent directement la sérialisation **par calendrier**, avec doublons, lettres mortes et messages planifiés (`Retry-After`).
- **Pas de MassTransit ni de Wolverine.** L'abstraction de bus tient en ~150 lignes, sans licence (MassTransit v9 est passé sous licence commerciale).
- **L'intervieweur comme organisateur**, plutôt qu'une boîte partagée : les limites d'envoi d'Exchange se répartissent entre les intervieweurs. Coût : une réattribution envoie une annulation, puis une nouvelle invitation.
- **Aucune attente de verrou** : quelques nouveaux essais de quelques millisecondes valent mieux que des interblocages sous charge.
- **Pas de nouvel essai automatique d'EF Core** (`EnableRetryOnFailure`). Rejouer une transaction de réservation à l'aveugle peut doubler un effet. Le client réessaie, et l'opération est idempotente.
- **Compromis assumés :**
  - La liste des heures peut avoir 2 s de retard. La réservation, elle, est toujours exacte.
  - L'invitation Teams arrive après la confirmation de la place.
  - Un déplacement de l'entrevue fait par l'intervieweur dans Outlook n'est pas encore suivi (voir § 9).

---

## 7. Lancer en local

Prérequis : .NET SDK 10, Node 22, Docker.

```bash
docker compose up -d                                   # PostgreSQL 17
dotnet run --project src/Rentree.Api                   # http://localhost:5080 : migre et ensemence (Development)
cd web && cp .env.example .env.local && npm install && npm run dev   # http://localhost:3000
```

Sur <http://localhost:3000> : cliquez sur « Ouvrir comme nouveau candidat » et réservez. Ajoutez ensuite, avec « Ajouter dans Outlook », une rencontre à la même heure pour voir Exchange avoir le dernier mot. Les deux organisations de démo ont des politiques de résolution différentes. `GET /dev/outlook/{boîte}` montre l'agenda simulé, et `GET /dev/stats` les invariants et les compteurs.

```bash
dotnet test                                                                                   # 21 tests (Testcontainers)
dotnet run -c Release --project tools/Rentree.LoadTest -- http://localhost:5080 college-horizon 1000 0      # rafale
dotnet run -c Release --project tools/Rentree.LoadTest -- http://localhost:5080 college-horizon 1000 0 100  # + 100 rencontres Outlook
Calendar__Fake__AmbiguousFailureRate=0.05 dotnet run -c Release --project src/Rentree.Api                   # chaos : réponses Graph perdues
Demo__InterviewersPerTenant=120 dotnet run -c Release --project src/Rentree.Api                             # données pour 10 000
```

En local, tout tourne dans un seul processus (`Messaging:Transport = InMemory`, avec des partitions qui reproduisent la garantie des sessions). En Azure, l'API et le [worker](src/Rentree.Worker/Program.cs) sont séparés et passent par Service Bus. → [`docs/azure.md`](docs/azure.md)

## 8. Structure

```
src/Rentree.Core/        domaine, réservation, outbox, bus, synchronisation Exchange
src/Rentree.Api/         API minimale : parcours candidat, webhook Graph, outils de démo
src/Rentree.Worker/      worker Azure : consommateur Service Bus, outbox, réconciliation
tests/Rentree.Tests/     tests d'intégration (PostgreSQL réel)
tools/Rentree.LoadTest/  « 9 h 00 » : N candidats, rencontres Outlook concurrentes, vérification des invariants
web/                     Next.js 16 : page candidat et démo
docs/                    architecture, décisions, dix mille, Azure
```

## 9. Ce qui est simulé, et ce que je ferais ensuite

**Simulé :** Exchange, Graph et Teams ([`FakeGraphCalendar`](src/Rentree.Core/Calendar/FakeGraphCalendar.cs)), ainsi que les courriels. Le transport Service Bus est écrit et compile, mais il n'a pas été exécuté contre un vrai espace de noms. Les limites d'envoi d'Exchange ne sont pas simulées (voir § 5).

**Ensuite :**
1. Adaptateur Graph réel : `POST /events` avec `isOnlineMeeting` et propriété étendue, `getSchedule`, requêtes `delta`, renouvellement des abonnements, notifications de cycle de vie (`missed` → réconciliation immédiate).
2. **Suivre le déplacement** d'une entrevue par l'intervieweur dans Outlook : Exchange a déjà prévenu le candidat, et la plateforme doit s'aligner sur la nouvelle heure.
3. Budget de débit par campagne et recul exponentiel côté client (premier point de rupture à 10 000).
4. Liste d'attente quand la campagne est pleine.
5. RLS PostgreSQL ; OpenTelemetry (retard de l'outbox, délai des invitations, 429 par locataire) ; gabarits FR/EN par organisation.

## 10. Outils utilisés

- **Testcontainers** : la concurrence est testée contre le vrai moteur PostgreSQL.
- **Documentation consultée** : Microsoft Graph (réunions en ligne, propriétés étendues, `transactionId`, abonnements, limites), limites d'Exchange Online, Azure Service Bus (sessions, doublons), PostgreSQL (`SKIP LOCKED`, verrous de ligne), Next.js 16.
