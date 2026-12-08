# Décisions et compromis

Chaque décision suit le même format : le contexte, ce que j'ai choisi, les options écartées et pourquoi, et ce que ça coûte.

---

## D1. .NET 10 (LTS)

- **Contexte :** décembre 2026. .NET 8 (LTS) a perdu son support le 10 novembre 2026. .NET 11 (STS, 24 mois) est sorti en novembre 2026.
- **Choix :** .NET 10, LTS jusqu'en novembre 2028.
- **Écarté :** .NET 8 (plus de correctifs de sécurité, rédhibitoire pour un SaaS qui traite des données de candidats). .NET 11 : support aussi long, mais l'écosystème suit encore. Npgsql 11 exige déjà `net11.0`, et les images de base et les outils Azure arrivent progressivement. Rien dans ce problème ne demande une fonctionnalité de .NET 11.
- **Coût :** une migration vers .NET 12 (LTS) en 2027-2028, sans difficulté particulière.
- **Ce que .NET 10 apporte ici :** `Guid.CreateVersion7()` (clés ordonnées dans le temps, donc des index B-tree compacts), `HybridCache` (micro-cache protégé contre la ruée), et les limiteurs de débit partitionnés intégrés à ASP.NET Core.

## D2. La réservation repose sur la base, pas sur un verrou distribué

- **Choix :** une instruction `UPDATE … WHERE Id = (SELECT … FOR NO KEY UPDATE SKIP LOCKED) RETURNING`, dans une transaction courte, en `READ COMMITTED`.
- **Pourquoi c'est correct :** la sous-requête verrouille la ligne choisie. Les transactions concurrentes **sautent** les lignes verrouillées au lieu d'attendre. La condition `BookedCount < Capacity` est évaluée sur la dernière version validée. La contrainte `CHECK` interdit physiquement la surréservation.
- **Écarté :**
  - *Verrou Redis ou Azure Blob lease* : un système de plus, et surtout une **double écriture**. Le verrou et la base peuvent diverger (expiration du verrou pendant une pause du GC).
  - *File d'attente devant la base (un seul consommateur qui réserve)* : c'est correct, mais le candidat ne sait plus de façon synchrone s'il a sa place. Il faudrait du polling ou du push pour une réponse qui prend 5 ms en base.
  - *Concurrence optimiste (rowversion et nouvel essai)* : sur une ligne très disputée, c'est une tempête de nouveaux essais. `SKIP LOCKED` répartit le travail au lieu de le rejouer.
  - *Isolation `SERIALIZABLE`* : correct, mais les échecs de sérialisation sous contention imposent des nouveaux essais côté application.
- **Piège rencontré :** `SKIP LOCKED` saute aussi les lignes dont la transaction va *annuler*, ainsi que les plages de groupe encore partiellement libres. Sans précaution, un candidat peut recevoir « complet » alors qu'il reste de la place. Le test `Group_slots_capacity_is_never_exceeded` échouait de façon intermittente.
- **Deuxième piège, introduit par ma première correction :** réessayer en mode *bloquant* (`FOR UPDATE`). Même avec un ordre de verrouillage stable, la rafale de 10 000 a produit **53 interblocages** (`40P01`) : une transaction tient une plage, en attend une autre, et l'inverse se produit ailleurs.
- **Correction finale :** **ne jamais attendre un verrou.** Toujours `SKIP LOCKED` ; si rien n'est obtenu mais que l'état validé montre encore de la place, courte pause aléatoire (quelques ms, croissante), puis nouvel essai, 6 fois au plus. `FOR NO KEY UPDATE` plutôt que `FOR UPDATE`, pour ne pas bloquer les insertions de réservations qui référencent la plage par clé étrangère. Résultat mesuré : **0 interblocage** à 10 000, par construction (aucune transaction n'attend). Le nouvel essai de la transaction victime d'un interblocage reste en place comme filet de sécurité.
- **Coût :** la logique critique est en SQL brut, donc les filtres globaux d'EF ne s'appliquent pas. `TenantId` est écrit explicitement, et un test vérifie l'isolation.

## D3. Le candidat réserve une heure, pas un intervieweur

- **Contexte :** la première version (plage précise) faisait 72 réservations sur 720 sous la rafale, avec 928 abandons. La contention n'était pas dans la base, elle était dans **le comportement des humains** : tout le monde visait les mêmes plages, et chaque 409 renvoyait tout le monde vers les mêmes remplacements.
- **Choix :** on affiche des heures avec le nombre de places, et le serveur attribue l'intervieweur. On ajoute « Prendre la première place libre ».
- **Résultat :** 720 sur 720 dans le pire cas, et zéro abandon tant qu'il reste de la place.
- **Coût :** le candidat ne choisit pas son intervieweur. Si une organisation en a besoin, par exemple pour un panel précis, c'est une option du locataire (on revient à la réservation par plage pour cette campagne). L'attribution suit l'ordre `BookedCount, Id`. Une répartition plus équitable de la charge des intervieweurs, au nombre d'entrevues de la journée, est une amélioration simple.

## D4. PostgreSQL

- **Choix :** Azure Database for PostgreSQL (serveur flexible) avec PgBouncer intégré.
- **Pourquoi :** `FOR UPDATE SKIP LOCKED` sert à la fois pour la réservation et pour l'outbox, avec les index uniques partiels, `jsonb` et `RETURNING`. Le coût est faible, et l'image se lance en 2 secondes dans Testcontainers, donc les tests de concurrence sont rapides et fiables.
- **Écarté :**
  - *Azure SQL* : un choix tout aussi valable. Le patron se transpose (`WITH (UPDLOCK, READPAST, ROWLOCK)`, index filtrés, `OUTPUT`). Si la plateforme existante est sur Azure SQL, je resterais sur Azure SQL.
  - *Cosmos DB* : les transactions se limitent à une partition logique. Partitionner par campagne crée une partition chaude à 9 h, et partitionner par plage interdit l'outbox transactionnelle. Le coût en RU sous la rafale est difficile à prévoir.
- **Coût :** une instance primaire unique pour les écritures. À notre échelle (quelques centaines d'écritures par seconde au pic), elle est loin de la saturation. Les lectures passent par le micro-cache.

## D5. Outbox transactionnelle

- **Problème :** « valider la réservation puis publier un message » est une double écriture. Si le processus meurt entre les deux, l'entrevue n'arrive jamais dans Outlook.
- **Choix :** le message est inséré dans la table `Outbox` **dans la même transaction**. Un répartiteur le publie (`FOR UPDATE SKIP LOCKED`, donc plusieurs instances possibles sans coordination) et l'API le réveille dès qu'elle a écrit.
- **Garantie :** livraison au moins une fois. Les doublons sont neutralisés par la détection des doublons de Service Bus (`MessageId` = identifiant d'outbox) et par des gestionnaires idempotents (recherche par propriété étendue avant de créer, transitions d'état conditionnelles, messages portant la plage visée pour ignorer les messages périmés).
- **Coût :** une table de plus à purger (travail planifié, ou partitionnement par jour).

## D6. Azure Service Bus avec sessions

- **Besoin :** (1) ne jamais écrire en parallèle dans le même calendrier, à cause des 429 de Graph et de l'ordre création → annulation ; (2) attendre `Retry-After` sans bloquer le reste ; (3) ne rien perdre ; (4) monter en charge selon la longueur de la file.
- **Choix :** une file avec `RequiresSession`, la détection des doublons et `MaxDeliveryCount = 6` (puis lettres mortes). `SessionId = locataire:intervieweur`. Un 429 entraîne un **message planifié** à `now + Retry-After`, et l'original est complété : la session reste libre. Le worker monte en charge avec KEDA selon le nombre de messages.
- **Écarté :**
  - *Storage Queues* : ni ordre ni sessions. Il faudrait recoder un verrou par calendrier.
  - *Event Grid* : de la diffusion d'événements, pas une file de travail avec nouveaux essais ordonnés.
  - *Event Hubs ou Kafka* : l'unité d'ordre est la partition, sans nouvel essai ni lettre morte par message. C'est surdimensionné pour quelques milliers de messages par heure.
  - *Hangfire sur PostgreSQL* : viable pour des tâches simples, mais aucune sérialisation par clé intégrée.
  - *MassTransit ou Wolverine* : utiles, mais l'abstraction nécessaire tient en ~150 lignes (`IMessageBus`, `MessageDispatcher`), et MassTransit v9 est passé sous licence commerciale.
- **Équité multi-locataire :** une organisation qui crée 5 000 entrevues occupe *ses* sessions (une par intervieweur). Les sessions des autres organisations continuent d'être servies (`MaxConcurrentSessions`).
- **En local :** `InMemoryBus` route chaque `SessionKey` vers l'une de 16 partitions traitées en série. C'est la même garantie, sans aucune dépendance.

## D7. Exchange a le dernier mot : recalculer plutôt qu'appliquer

- **Choix :** les webhooks et la réconciliation alimentent un miroir local des rencontres Outlook (`ExternalBusy`). Ensuite, **un seul algorithme** recalcule l'état des plages d'une fenêtre à partir de ces faits. Le gestionnaire de création **revérifie l'agenda** (`calendarView`) juste avant d'inviter.
- **Pourquoi :** les webhooks Graph arrivent en double, dans le désordre, en retard ou pas du tout. Un recalcul idempotent rend tous ces cas équivalents, et la réconciliation devient le même code appelé sur une fenêtre plus large. La revérification ferme la fenêtre entre la réservation et l'arrivée du webhook.
- **Ce que j'ai écarté :** une politique « le candidat gagne » (garder l'entrevue par-dessus la rencontre de l'intervieweur). Elle contredit directement la règle : si la base peut ignorer Exchange, Exchange n'a pas le dernier mot.
- **Ce qui reste configurable par locataire :** la manière de retomber sur ses pieds, en données (`ConflictResolution`) :
  - `ReassignThenAsk` (défaut) : un collègue libre à la même heure prend l'entrevue. Le candidat garde son heure, reçoit une annulation puis une nouvelle invitation. Sans collègue libre, on lui envoie un lien pour choisir une autre heure.
  - `AskCandidate` : on demande toujours au candidat (par exemple en santé, où l'intervieweur n'est pas interchangeable).
- **L'intervieweur supprime l'entrevue dans Outlook :** c'est aussi Exchange qui parle. La plage est bloquée (on ne la redonne pas à quelqu'un d'autre) et la réservation est résolue comme ci-dessus.
- **Organisateur = intervieweur**, pas une boîte « recrutement@ » partagée : les limites d'envoi d'Exchange Online (environ 30 messages/min, 10 000 destinataires/jour par boîte) se répartissent, et l'entrevue vit dans l'agenda qui fait foi. Coût : une réattribution ne peut pas « déplacer » l'événement chez un autre organisateur ; elle annule, puis réinvite (chaînage, voir [`architecture.md`](architecture.md) § 2).
- **Coût :** jusqu'à 15 minutes de retard si un webhook est perdu *et* que l'entrevue est déjà envoyée. On peut raccourcir l'intervalle pendant une campagne active. Le déplacement d'une entrevue par l'intervieweur n'est pas encore suivi.

## D8. Lien signé (HMAC) plutôt qu'un compte candidat

- **Choix :** le jeton `version.charge.signature` contient le locataire, la campagne, le candidat, le courriel et l'expiration. Il se valide sans aller en base. La clé vient de Key Vault, et le préfixe de version permet la rotation.
- **Pourquoi :** zéro friction pour le candidat (pas de création de compte à 9 h), et une validation à coût nul. Le locataire n'est **jamais** lu d'un paramètre client.
- **Coût :** un lien transféré donne accès à la réservation de ce candidat. C'est acceptable pour une prise de rendez-vous, et c'est le modèle de Calendly et de ses semblables. On le mitige avec une expiration courte et la possibilité de régénérer le lien.

## D9. Limite de débit par locataire, dans l'API

- **Choix :** un token bucket par locataire (budget en configuration), avec une file d'attente pour les rafales. Les jetons invalides ont un budget minuscule par adresse IP.
- **Pourquoi :** c'est la protection contre le voisin bruyant. La file d'attente du limiteur joue le rôle d'une mini salle d'attente.
- **Coût :** le budget est par instance. Avec N instances, le budget réel vaut N × la limite. Pour une limite globale exacte, on la pose aussi à la périphérie (règles de limitation d'Azure Front Door), et le limiteur de l'API sert de filet.

## D10. Pas de nouvel essai automatique d'EF Core

- `EnableRetryOnFailure` rejoue la transaction entière. Sur une réservation, un dépassement de délai *après* validation pourrait réserver deux fois si l'opération n'était pas idempotente. J'ai préféré une erreur explicite et un nouvel essai côté client sur une opération idempotente, grâce à l'index unique partiel.

## D11. Next.js 16 comme BFF

- **Choix :** Server Components pour la lecture, Server Actions pour les mutations. Le navigateur ne parle jamais à l'API : pas de CORS, aucune URL interne exposée, un seul domaine. Le squelette est prérendu et les données arrivent en streaming (Cache Components et `<Suspense>`).
- **Le cache est côté API, pas dans Next.js.** Une seule source de vérité pour la fraîcheur des places : un cache Next.js en plus aurait doublé le retard possible.
- **Le front gère la rafale :** il réessaie discrètement sur 429 (avec un délai aléatoire), affiche les remplacements sur 409 et propose « première place libre ».

## D12. Ce que je n'ai volontairement **pas** fait

- **Pas de microservices.** Deux processus (l'API et le worker) partagent le même code et la même base. La séparation existe pour la mise à l'échelle indépendante, pas pour le découpage organisationnel.
- **Pas de CQRS ni d'event sourcing.** Le modèle de lecture se résume à un `GROUP BY` mis en cache 2 secondes.
- **Pas de salle d'attente (Queue-it, etc.).** À 1 000 candidats, c'est inutile. Ce serait la réponse à partir de 100 000.
- **Pas d'envoi des liens par vagues.** C'est pourtant le levier le plus simple (ne pas envoyer 1 000 liens à 9 h 00 pile). C'est une décision d'affaires, et j'ai voulu que le système tienne le pire cas sans en dépendre.
