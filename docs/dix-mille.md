# Ce qui casse en premier quand mille candidats deviennent dix mille

J'ai répondu par la mesure plutôt que par la théorie. Même code, même banc, trois charges.

**Banc :** un seul conteneur Linux de **4 vCPU** qui fait tourner à la fois PostgreSQL 17, l'API (.NET 10, Release, transport en mémoire) et le générateur de charge. À 10 000 candidats : 120 intervieweurs, soit 7 200 places. Le simulateur Graph applique une latence de 40 à 150 ms et une limite de 4 écritures par seconde par boîte aux lettres. Outil : [`tools/Rentree.LoadTest`](../tools/Rentree.LoadTest/Program.cs).

| | 1 000 en 60 s | 10 000 en 60 s, limite par défaut | 10 000 en 60 s, limite relevée | 10 000 dans la même seconde |
|---|---|---|---|---|
| Réservés / places | 720 / 720 | 7 200 / 7 200 | 7 200 / 7 200 | 7 200 / 7 200 |
| Réservation p50 · p95 | **7 ms · 12 ms** | 2,0 s · **10,6 s** | 43 ms · 645 ms | 15,0 s · 20,7 s |
| Réponses 429 (limite du locataire) | 0 | **27 565** | 0 | 0 |
| Conflits 409 | 0 | 3 484 | 50 | **17 280** |
| Invitations Teams à jour après la dernière réservation | 0,1 s | 167 s | **131 s** | 180 s |
| Surréservations · candidats en double · **invitations en double** | 0 · 0 · **0** | 0 · 0 · **0** | 0 · 0 · **0** | 0 · 0 · **0** |
| Interblocages PostgreSQL | 0 | 4 → **0** après correction | 0 | 53 → **0** après correction |

**La justesse ne casse jamais.** Aucune plage donnée deux fois et aucune invitation envoyée deux fois, dans aucun scénario, y compris avec 5 % de réponses Graph perdues. Ce qui casse, dans l'ordre :

---

## 1. Notre propre protection, combinée aux nouveaux essais des clients (mesuré)

La limite de débit par locataire (300 req/s, file comprise) est réglée pour 1 000 candidats. À 10 000 par minute, elle rejette, les clients réessaient, et chaque nouvel essai consomme à nouveau du budget. Résultat : **27 565 réponses 429** pour 10 000 personnes, et une p95 de 10,6 s, alors que la base n'est pas chargée. La même charge avec la limite relevée donne une p95 de 645 ms.

**Leçon :** un mécanisme de protection dimensionné pour 1 000 devient la panne à 10 000. Une limite fixe ne suffit pas.

**Correctifs :**
- **Budget par campagne.** Le locataire planifie l'envoi des liens, on sait donc combien de personnes arrivent et quand. Le budget est relevé pendant la fenêtre de la campagne.
- **Nouvel essai avec recul exponentiel et gigue** côté client, et un `Retry-After` calculé à partir de la file du limiteur au lieu d'un « 1 seconde » fixe.
- **Limite globale à la périphérie** (Azure Front Door). La limite de l'API est par instance : avec N réplicas, le budget réel est N fois plus grand.

## 2. L'effet de foule (mesuré)

À 10 000 clics simultanés, tout le monde vise lundi matin : **17 280 conflits**, soit 2,4 requêtes de réservation par candidat. La charge réelle est donc 2,4 fois la charge nominale. C'est ce qui avait rendu la toute première version inutilisable (72 réservations sur 720, voir le README). La réservation par heure et le bouton « première place libre » l'ont rendu supportable, mais l'amplification croît avec la taille de la foule.

**Correctifs :**
- Mettre « première place libre » en avant comme action principale à forte affluence.
- Proposer des heures de remplacement **réparties au hasard** parmi les plus proches, au lieu des 6 mêmes pour tout le monde.
- **Envoyer les liens par vagues** (par exemple 2 000 toutes les 2 minutes). C'est le levier le plus simple, mais c'est une décision d'affaires.
- Au-delà d'environ 100 000 personnes simultanées : une salle d'attente virtuelle.

## 3. Les verrous (mesuré, corrigé)

Ma première correction du piège de `SKIP LOCKED` réessayait en `FOR UPDATE` bloquant. À 1 000 candidats, rien. À 10 000 simultanés, **53 interblocages**. Le journal PostgreSQL montrait un cycle à trois transactions : une transaction qui attend une ligne, la voit refusée au re-contrôle, passe à la suivante en gardant ses verrous.

Le nouvel essai de la transaction victime les absorbait sans erreur visible, mais c'était du travail gaspillé au pire moment. **Correction :** ne jamais attendre de verrou. On reste toujours en `SKIP LOCKED` et on réessaie après une pause aléatoire de quelques millisecondes. Une transaction qui n'attend jamais ne peut participer à aucun cycle : **0 interblocage** par construction, confirmé sous la même charge.

## 4. Le délai avant l'invitation Teams (mesuré)

La place du candidat est confirmée en 7 à 43 ms, et l'accusé de réception part tout de suite. Mais l'invitation Teams, qui est l'engagement réel, arrive **jusqu'à 2 à 3 minutes plus tard** pour 7 200 réservations. Ce délai croît linéairement avec le volume. Sa capacité dépend de la concurrence du worker (16 partitions en local ; `MaxConcurrentSessions` × réplicas en Azure) et, au bout du compte, des limites Graph par boîte aux lettres (4 requêtes concurrentes, 10 000 requêtes par 10 minutes).

**Pourquoi c'est grave :** « l'agenda Exchange a le dernier mot ». Plus la fenêtre entre la réservation et l'invitation est longue, plus un intervieweur a de chances d'ajouter une rencontre entre-temps. Il en résulte plus de réattributions et d'annulations.

**Correctifs :**
- Monter le worker en charge selon la longueur de la file (KEDA).
- Réduire les appels Graph : on en fait 3 par réservation (recherche par clé, vérification de l'agenda, création). On peut les regrouper par `$batch` (jusqu'à 20 requêtes) et vérifier l'agenda une fois par intervieweur et par lot plutôt qu'une fois par réservation.
- Exposer le statut « invitation envoyée » au candidat (c'est fait dans la page) et alerter si la file dépasse un seuil.

## 5. Les limites d'envoi d'Exchange Online (non mesurable ici, à vérifier en vrai)

L'invitation Teams est un courriel envoyé par la **boîte de l'organisateur**. Exchange Online limite l'envoi à environ **30 messages par minute** et **10 000 destinataires par jour** par boîte aux lettres.

- Avec l'intervieweur comme organisateur (mon choix), 7 200 invitations sur 120 intervieweurs donnent 60 chacun : aucun problème.
- Avec une boîte partagée « recrutement@ » comme organisatrice, un choix tentant parce qu'une réattribution ne serait alors qu'un changement de participant, **7 200 invitations prendraient 4 heures, et le plafond quotidien bloquerait au-delà de 10 000**. C'est ce qui casserait en premier en production, et aucun test de charge sur le code ne le montrerait.

C'est pour cela que l'organisateur est l'intervieweur. Le compromis : une réattribution envoie une annulation, puis une nouvelle invitation d'un autre organisateur.

## 6. Les connexions PostgreSQL (projection)

Pour absorber la rafale de 10 000 par mise à l'échelle horizontale, avec par exemple 10 réplicas d'API et 200 connexions par pool, on obtient 2 000 connexions, au-delà de `max_connections`. Il faut donc **PgBouncer** (intégré au serveur flexible), en mode transaction, et des pools plus petits. La transaction de réservation dure quelques millisecondes : 20 à 50 connexions par réplica suffisent.

## 7. Les courriels de la plateforme (non mesuré)

10 000 liens plus 7 200 accusés de réception passent par Azure Communication Services. Ses quotas d'envoi par défaut sont bas et doivent être relevés **avant** la rentrée, par demande au support.

---

## Ce qui ne casse pas

- **La ligne chaude dans PostgreSQL.** `SKIP LOCKED` répartit la course : à 10 000 par minute avec la limite relevée, la réservation reste sous la seconde au p99 sur 4 vCPU partagés.
- **La lecture des heures disponibles.** Le micro-cache de 2 secondes fait une requête SQL par campagne, par instance et par fenêtre de 2 secondes, quelle que soit la foule.
- **L'ingestion des webhooks.** Elle se résume à une insertion dans l'outbox et un `202`.
- **L'isolation entre locataires.** Rien dans la charge ne la touche.

## Reproduire

```bash
docker compose up -d
Demo__InterviewersPerTenant=120 dotnet run -c Release --project src/Rentree.Api
dotnet run -c Release --project tools/Rentree.LoadTest -- http://localhost:5080 college-horizon 10000 60   # 10 000 en 60 s
dotnet run -c Release --project tools/Rentree.LoadTest -- http://localhost:5080 college-horizon 10000 0    # même seconde
# Chaos : 5 % des créations Graph réussissent mais la réponse se perd
Calendar__Fake__AmbiguousFailureRate=0.05 dotnet run -c Release --project src/Rentree.Api
```

Pour relever la limite du locataire : `UPDATE "Tenants" SET "RequestsPerSecond" = 100000;`, puis redémarrer l'API.
