# Combat rejoin prototype (not a release)

Normal launches use 0.2.47's existing between-room admission. The battle
path requires `SPIRELINK_EXPERIMENT_COMBAT_REJOIN=1` on both test peers
and an already authenticated original-seat claim. Do not enable it with
a production save. Exact ordinary same-owner hand choice recovery also
requires `SPIRELINK_EXPERIMENT_COMBAT_CHOICE_REJOIN=1` on both peers.

## Admission

1. The host journals native actions and checksums from combat start in
   memory. No additional replay files are written by the mod.
2. At a quiescent player turn, stage the disconnected original seat,
   send a bounded reliable replay with an integrity hash, and deny all
   inbound gameplay from the staged connection.
3. The guest loads the room using its real client and replays past
   actions without sending those old requests into the live match.
4. Before sending Ready, require a contiguous native checksum prefix,
   exact action/hook/choice/map cursors and the same final native combat
   state digest. Recheck the unchanged host fence before broadcasting.
5. Expiry, buffer invalidation or disagreement terminates only the
   returning connection. Do not change the battle or restore the host.

A choice pending on an original player can already be identified by
native action ID, choice ID and seat on both peers. That observation is
not a substitute for testing a restored local selector and an actual
player reply on the resumed battle. Completed supported card choices replay the native result and action
resume while historical ENet output is fenced. Unsupported choice types,
multiple unresolved selectors, active effects or a moving host fence
must not be silently applied or skipped.

## Diagnostics gates

- Envelope unit suite: attempt scoping, paced native chunk format,
  bounds, corrupt or out-of-order payload, full digest, pending tuple.
- Native choice suite: real stock action/choice coroutine, exact seat
  and ID, reject wrong or retired waits, no automatic choice.
- Isolated ENet scene harness: distinguish staged transfer, engine
  catch-up and actual post-commit turns; each is a separate assertion.
