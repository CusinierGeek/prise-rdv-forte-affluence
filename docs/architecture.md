# Architecture : les flux en détail

## 1. Réserver à 9 h 00

```mermaid
sequenceDiagram
    autonumber
    actor C as Candidat
    participant W as Next.js (Server Action)
    participant A as API .NET
    participant P as PostgreSQL
    participant D as Répartiteur d'outbox
    participant B as Service Bus
    participant K as Worker
    participant G as Microsoft Graph

    C->>W: clic « Réserver lundi 9 h 00 »
    W->>A: POST /api/b/{jeton}/book { startsAt }
    A->>A: vérifie le jeton HMAC → locataire, campagne, candidat
    A->>A: limite de débit du locataire
    A->>P: BEGIN
    A->>P: UPDATE Slots … WHERE Id = (SELECT … FOR NO KEY UPDATE SKIP LOCKED) RETURNING
    alt une plage libre à cette heure
        A->>P: INSERT Booking + 2 × INSERT Outbox
        A->>P: COMMIT
        A-->>W: 201 { réservation }
        W-->>C: « C'est réservé ✓ »
        A--)D: réveil
        D->>P: SELECT … FROM Outbox FOR UPDATE SKIP LOCKED
        D->>B: publier (SessionId = locataire:intervieweur, MessageId = outbox)
        B->>K: un message à la fois par session
        K->>G: GET events?$filter=propriété étendue = clé de réservation
        alt déjà créée (réponse perdue lors d'un essai précédent)
            K->>P: adopter l'événement existant (aucune 2e invitation)
        else absente
            K->>G: GET calendarView (Exchange a le dernier mot)
            alt l'intervieweur est occupé à cette heure
                K->>K: réconcilier → résolution (voir § 2)
            else libre
                K->>G: POST /users/{boîte}/events (isOnlineMeeting, propriété étendue, transactionId)
                Note over G,C: Exchange envoie l'invitation Teams au candidat
                alt 429 Too Many Requests
                    K->>B: replanifier à now + Retry-After
                else 201
                    K->>P: Booking.CalendarSync = Synced (conditionnel : même plage)
                end
            end
        end
    else plus aucune place à cette heure
        A->>P: ROLLBACK
        A->>P: heures libres les plus proches (sans cache)
        A-->>W: 409 { alternatives }
        W-->>C: « Quelqu'un vient de prendre la dernière place. Voici les plus proches »
    end
```

Le candidat ne passe que par les étapes 1 à 7, et la plus lente coûte quelques millisecondes en base. Tout ce qui suit le `COMMIT` est asynchrone, et ne peut ni le ralentir ni faire échouer sa réservation.

## 2. L'intervieweur ajoute une rencontre dans Outlook (Exchange a le dernier mot)

```mermaid
sequenceDiagram
    autonumber
    actor I as Intervieweur
    participant O as Outlook / Exchange
    participant A as API (webhook)
    participant P as PostgreSQL
    participant K as Worker (session de l'intervieweur A)
    participant K2 as Worker (session du collègue B)
    actor C as Candidat

    I->>O: ajoute « Comité » lundi 9 h – 10 h
    O->>A: POST /webhooks/graph { subscriptionId, clientState, resource }
    A->>P: vérifie clientState, INSERT Outbox (CalendarChanged)
    A-->>O: 202 (en quelques ms)
    P-->>K: via outbox → Service Bus (même session que les créations d'entrevues de A)
    K->>O: GET l'événement (ignoré s'il porte notre propriété étendue : c'est notre entrevue)
    K->>P: met à jour le miroir ExternalBusy, recalcule les plages de 9 h à 10 h
    Note over K,P: plage libre → Blocked<br/>plage réservée → résolution selon la politique du locataire
    alt ReassignThenAsk et un collègue B libre à 9 h
        K->>P: claim d'une plage de B (SKIP LOCKED), Booking.SlotId ← B, Outbox Remove(A, ThenInvite = B)
        K->>O: annuler l'entrevue chez A (Exchange envoie l'annulation)
        K->>P: Outbox Create dans la session de B (seulement maintenant)
        P-->>K2: via Service Bus
        K2->>O: créer l'entrevue chez B
        O-->>C: nouvelle invitation Teams, même heure
    else AskCandidate, ou aucun collègue libre
        K->>P: Booking → NeedsReschedule, place libérée, Outbox (annuler chez A, courriel avec nouveau lien)
        O-->>C: annulation
    end
```

**Pourquoi la nouvelle invitation est chaînée après l'annulation.** A et B ont des sessions différentes, donc aucun ordre entre elles. Si les deux messages partaient ensemble, la nouvelle invitation pourrait arriver *avant* l'annulation, et le candidat aurait deux entrevues valides. Le compteur `DuplicateInvitations` du faux Graph a détecté exactement ce cas ; c'est le gestionnaire d'annulation qui met désormais en file la création chez B.

**Variantes couvertes :**
- *La rencontre arrive avant l'invitation et le webhook n'est pas encore là* : la revérification de `calendarView` dans le gestionnaire de création l'attrape. Aucune invitation n'est envoyée chez l'intervieweur occupé.
- *L'intervieweur supprime l'entrevue elle-même* : Exchange a déjà envoyé l'annulation. La plage est bloquée et la réservation est résolue de la même façon, sans annulation à envoyer.
- *Webhook perdu* : la réconciliation (toutes les 15 minutes) envoie un message `calendar.reconcile` par intervieweur, dans la **même session**. Elle relit le calendrier sur l'horizon de la campagne et applique le même recalcul.

## 3. Pourquoi chaque garantie tient

| Garantie | Mécanisme | Testé par |
|---|---|---|
| Jamais plus de réservations que de places | `UPDATE` conditionnel + `SKIP LOCKED` + `CHECK (BookedCount <= Capacity)` | `Two_hundred_candidates_at_the_same_time_exactly_as_many_winners_as_spots`, `Group_slots_capacity_is_never_exceeded` |
| Un candidat = une réservation | index unique partiel, et rollback qui annule l'incrément | `Same_candidate_clicking_everywhere_at_once_gets_a_single_booking` |
| Annuler deux fois ne libère qu'une place | transition d'état conditionnelle (`WHERE Status = Confirmed`) | `Two_simultaneous_cancellations_free_the_spot_only_once` |
| « Première place libre » remplit tout, sans conflit | `SKIP LOCKED` sur toute la campagne | `First_available_fills_the_whole_campaign_without_any_conflict` |
| Aucune fuite entre locataires | locataire issu du jeton, filtres EF fermés par défaut, `TenantId` explicite dans le SQL brut | `A_link_from_one_organization_cannot_book_at_another`, `Without_a_tenant_set_queries_see_nothing` |
| Une seule invitation Teams par réservation | outbox + recherche par propriété étendue avant création + session par intervieweur + détection des doublons ; 429 → replanification | `A_booking_sends_exactly_one_Teams_invitation`, `Lost_response_after_creation_the_retry_does_not_resend_the_invitation`, `Message_delivered_several_times_in_parallel_single_invitation`, `Graph_429s_delay_invitations_without_losing_or_duplicating_any`, `Candidate_cancellation_sends_a_single_cancellation` |
| Réattribution sans double invitation | nouvelle invitation chaînée après l'annulation (`ThenInviteSlotId`), messages périmés ignorés | `Outlook_meeting_over_an_interview_reassigns_it_to_a_free_colleague_at_the_same_time` (vérifie `DuplicateInvitations == 0`) |
| Exchange a le dernier mot | revérification avant d'inviter, webhook + recalcul idempotent + réconciliation, suppression par l'intervieweur respectée | `Meeting_added_before_the_invitation_and_webhook_not_yet_arrived_no_invitation_to_the_busy_interviewer`, `Interviewer_deletes_the_interview_in_Outlook_the_booking_is_reassigned`, `Outlook_meeting_and_no_free_colleague_the_candidate_picks_another_time`, `AskCandidate_policy_the_candidate_chooses_even_if_a_colleague_is_free`, `Meeting_deleted_in_Outlook_the_slot_becomes_available_again`, `Lost_webhook_reconciliation_catches_up` |
| Webhook falsifié rejeté | `clientState` propre à chaque abonnement, comparaison à temps constant | `A_Graph_notification_with_a_wrong_clientState_is_rejected` |

## 4. L'adaptateur Microsoft Graph réel (à écrire)

`ICalendarGateway` a été dessinée à partir des appels Graph réels. L'adaptateur est un remplacement direct de `FakeGraphCalendar` :

| Méthode | Appel Graph |
|---|---|
| `CreateInterviewAsync` | `POST /users/{boîte}/events` avec `isOnlineMeeting: true`, `onlineMeetingProvider: teamsForBusiness`, le candidat en participant, la propriété étendue `rentree:{réservation}` et `transactionId`. Sur un 429, lire `Retry-After` et lever `RetryLaterException` |
| `FindInterviewAsync` | `GET /users/{boîte}/events?$filter=singleValueExtendedProperties/any(ep: ep/id eq '{id}' and ep/value eq '{clé}')` |
| `CancelInterviewAsync` | `POST /users/{boîte}/events/{id}/cancel` (Exchange prévient le candidat ; un 404 vaut succès) |
| `GetEventAsync` | `GET /users/{boîte}/events/{id}?$expand=singleValueExtendedProperties(…)` |
| `ListEventsAsync` | `GET /users/{boîte}/calendarView?startDateTime=…&endDateTime=…`, puis `calendarView/delta` pour une réconciliation incrémentale |

S'y ajoutent : `POST /subscriptions` (changeType `created,updated,deleted`, `clientState` aléatoire stocké dans `CalendarSubscriptions`) avec renouvellement planifié avant expiration, et prise en charge des notifications de cycle de vie (`reauthorizationRequired`, `missed`). Une notification `missed` déclenche une réconciliation immédiate de l'intervieweur. Le jeton d'application est obtenu **par locataire client** (application multi-locataire avec consentement administrateur).

Limites à respecter : côté Graph, 4 requêtes concurrentes et 10 000 requêtes par 10 minutes, par application et par boîte aux lettres (la session Service Bus garantit une seule requête à la fois par boîte). Côté Exchange Online, les limites d'**envoi** (environ 30 messages par minute et 10 000 destinataires par jour, par boîte) : c'est pourquoi l'organisateur est l'intervieweur, et non une boîte de recrutement partagée (voir [`dix-mille.md`](dix-mille.md)).
