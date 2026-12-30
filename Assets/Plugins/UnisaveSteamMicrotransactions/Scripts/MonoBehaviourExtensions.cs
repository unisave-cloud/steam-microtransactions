using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LightJson;
using Steamworks;
using Unisave.Facets;
using Unisave.Serialization;
using UnityEngine;

namespace Unisave.SteamMicrotransactions.Steam
{
    /// <summary>
    /// Allows you to interact with steam microtransactions from mono behaviours
    /// </summary>
    public static class MonoBehaviourExtensions
    {
        /// <summary>
        /// Downloads metadata about a steam product, localized into the
        /// specified currency and language.
        /// </summary>
        public static async Task<LocalizedProductInfo> DownloadProductInfo<TProduct>(
            this MonoBehaviour monoBehaviour,
            string currency,
            string language
        ) where TProduct : SteamProduct
        {
            List<string> typeNames = new List<string>() {
                typeof(TProduct).FullName
            };
            
            var infos = await monoBehaviour.CallFacet(
                (SteamPurchasingServerFacet f) => f.DownloadProductsInfo(
                    currency,
                    language,
                    typeNames
                )
            );
            
            return infos[0];
        }
        
        #region "Checkout flow and its callbacks"
        
        /// <summary>
        /// For how many seconds should we wait for the Steam Overlay to open?
        /// (just open, not close - that depends on the player)
        /// This is used to detect issues with the Steam Overlay not opening,
        /// for example during faulty Steam Client communication.
        /// </summary>
        public const int OverlayOpeningTimeoutSeconds = 30;

        private static int checkoutInProgress;

        // Steam can dispatch a response before InitiateTransaction returns
        // the server-assigned order ID. Never finalize a different order.
        private sealed class CheckoutCallbacks
        {
            private readonly Dictionary<ulong, bool> earlyResponses
                = new Dictionary<ulong, bool>();
            private ulong? orderId;
            private readonly TaskCompletionSource<bool> overlayOpened
                = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> authorization
                = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnOverlay(GameOverlayActivated_t payload)
            {
                if (payload.m_bActive == 1 && !payload.m_bUserInitiated)
                    overlayOpened.TrySetResult(true);
            }

            public void OnAuthorization(MicroTxnAuthorizationResponse_t response)
            {
                ulong id = response.m_ulOrderID;
                bool authorized = response.m_bAuthorized == 1;
                if (!orderId.HasValue)
                {
                    if (!earlyResponses.ContainsKey(id))
                        earlyResponses.Add(id, authorized);
                }
                else if (orderId.Value == id)
                {
                    authorization.TrySetResult(authorized);
                }
            }

            public async Task<bool> WaitForAuthorization(ulong id)
            {
                orderId = id;
                if (earlyResponses.TryGetValue(id, out bool authorized))
                    return authorized;

                // An authorization also proves that the overlay opened.
                // Only opening is timed. The player can take as long as needed.
                using (var cancellation = new CancellationTokenSource())
                {
                    Task timeout = Task.Delay(
                        TimeSpan.FromSeconds(OverlayOpeningTimeoutSeconds),
                        cancellation.Token
                    );
                    await Task.WhenAny(overlayOpened.Task, authorization.Task, timeout);
                    cancellation.Cancel();

                    if (!overlayOpened.Task.IsCompleted && !authorization.Task.IsCompleted)
                    {
                        // A local timeout is not a payment failure. Uploading
                        // it as an exception would overwrite the order state.
                        throw new TimeoutException(
                            $"The Steam Overlay did not open within {OverlayOpeningTimeoutSeconds} seconds. " +
                            "The transaction status is unknown."
                        );
                    }
                }
                return await authorization.Task;
            }
        }

        /// <summary>
        /// Accepts a Steam microtransaction proposal as an argument and
        /// performs the UI flow with the player. First, it sends the proposal
        /// to the Unisave steam purchasing server, initiates the transaction.
        /// This opens the Steam Overlay UI. The player now either checks out
        /// or aborts. Then the transaction is finalized and if successful,
        /// the purchased items are given to the player. Then this method
        /// returns with a description of what happened.
        /// </summary>
        /// <param name="monoBehaviour"></param>
        /// <param name="transactionProposal"></param>
        /// <returns></returns>
        public static UnisaveOperation<CheckoutFlowResult> DoSteamCheckoutFlow(
            this MonoBehaviour monoBehaviour,
            SteamTransactionEntity transactionProposal
        ) => new UnisaveOperation<CheckoutFlowResult>(monoBehaviour, async () =>
        {
            if (!SteamManagerProxy.Initialized)
            {
                throw new InvalidOperationException(
                    "SteamManager must be initialized before " +
                    "initiating a microtransaction."
                );
            }
            
            if (Interlocked.CompareExchange(ref checkoutInProgress, 1, 0) != 0)
            {
                throw new InvalidOperationException(
                    "Only one Steam microtransaction can be handled at a time."
                );
            }

            try
            {
                // Only delivery of the final result belongs to the UI.
                // Finish the order even if its initiating panel disappears.
                var callbacks = new CheckoutCallbacks();
                using (Callback<GameOverlayActivated_t>.Create(callbacks.OnOverlay))
                using (Callback<MicroTxnAuthorizationResponse_t>.Create(callbacks.OnAuthorization))
                {
                    var transaction = await FacetClient.CallFacet(
                        (SteamPurchasingServerFacet f) =>
                            f.InitiateTransaction(transactionProposal)
                    );
                    bool authorized = await callbacks.WaitForAuthorization(transaction.OrderId);
                    var final = await FacetClient.CallFacet(
                        (SteamPurchasingServerFacet f) =>
                            f.FinalizeTransaction(transaction.OrderId, authorized)
                    );
                    return authorized
                        ? CheckoutFlowResult.FromSuccess(final)
                        : CheckoutFlowResult.FromAbort();
                }
            }
            catch (Exception e)
            {
                return CheckoutFlowResult.FromException(e);
            }
            finally
            {
                Interlocked.Exchange(ref checkoutInProgress, 0);
            }
        });

        #endregion

        /// <summary>
        /// Wrap your client-side product-granting code in this method to
        /// report exceptions and success to the server to update the
        /// transaction state appropriately. This should be done right after
        /// the DoSteamCheckoutFlow method returns and does so successfully.
        /// </summary>
        /// <param name="monoBehaviour"></param>
        /// <param name="flowResult">The result of the checkout flow, so that
        /// this method can read the transaction entity.</param>
        /// <param name="action">The code block that this method wraps,
        /// that actually grants the purchased products. Persist the order ID
        /// with the inventory change if it must survive a crash inside this
        /// action. This wrapper records successful returns in PlayerPrefs.</param>
        public static Task GiveProductsToPlayerClientSide(
            this MonoBehaviour monoBehaviour,
            CheckoutFlowResult flowResult,
            Action action
        )
        {
            return monoBehaviour.GiveProductsToPlayerClientSide(
                flowResult,
                () => {
                    action.Invoke();
                    return Task.CompletedTask;
                }
            );
        }
        
        /// <summary>
        /// Wrap your client-side product-granting code in this method to
        /// report exceptions and success to the server to update the
        /// transaction state appropriately. This should be done right after
        /// the DoSteamCheckoutFlow method returns and does so successfully.
        /// </summary>
        /// <param name="monoBehaviour"></param>
        /// <param name="flowResult">The result of the checkout flow, so that
        /// this method can read the transaction entity.</param>
        /// <param name="action">The code block that this method wraps,
        /// that actually grants the purchased products. Persist the order ID
        /// with the inventory change if it must survive a crash inside this
        /// action. This wrapper records successful returns in PlayerPrefs.</param>
        public static async Task GiveProductsToPlayerClientSide(
            this MonoBehaviour monoBehaviour,
            CheckoutFlowResult flowResult,
            Func<Task> action
        )
        {
            // check transaction was successful
            if (!flowResult.WasSuccess)
                throw new ArgumentException(
                    "Cannot give products to player because the " +
                    "transaction did not succeed."
                );
            
            SteamTransactionEntity transaction = flowResult.Transaction;
            if (transaction.State == SteamTransactionState.ClientSideCompleted)
                return;
            if (transaction.State != SteamTransactionState.Completed)
                throw new InvalidOperationException(
                    "Only completed transactions can be client-side completed."
                );

            // Calls run on Unity's main thread. Publish the shared task before
            // invoking any user code, including a synchronous grant.
            string key = $"Unisave.Steam.Grant.{transaction.EntityId}.{transaction.OrderId}";
            if (!pendingGrants.TryGetValue(key, out Task pending))
            {
                var start = new TaskCompletionSource<bool>();
                pending = CompleteGrant(start.Task, key, transaction, action);
                pendingGrants.Add(key, pending);
                start.SetResult(true);
            }

            // Preserve the caller lifetime for UI continuations, without
            // tying delivery of the receipt to that lifetime.
            if (ReferenceEquals(monoBehaviour, null) || pending.IsCompleted)
                await pending;
            else
                await new UnisaveOperation(monoBehaviour, pending);

            transaction.State = SteamTransactionState.ClientSideCompleted;
        }

        private static readonly Dictionary<string, Task> pendingGrants
            = new Dictionary<string, Task>();

        private static async Task CompleteGrant(
            Task start, string key, SteamTransactionEntity transaction, Func<Task> action
        )
        {
            await start;
            try
            {
                // Persist a successful grant before sending the receipt. A
                // lost reply must only cause the receipt to be sent again.
                const int granted = 1;
                const int acknowledged = 2;
                int state = PlayerPrefs.GetInt(key, 0);
                if (state == acknowledged)
                    return;

                if (state != granted)
                {
                    await GrantProducts(transaction, action);
                    PlayerPrefs.SetInt(key, granted);
                    PlayerPrefs.Save();
                }

                await FacetClient.CallFacet(
                    (SteamPurchasingServerFacet f) => f.NotifyOfClientSideCompletion(
                        transaction.OrderId,
                        transaction.EntityId
                    )
                );
                PlayerPrefs.SetInt(key, acknowledged);
                PlayerPrefs.Save();
            }
            finally
            {
                pendingGrants.Remove(key);
            }
        }

        private static async Task GrantProducts(
            SteamTransactionEntity transaction, Func<Task> action
        )
        {
            try
            {
                // give products to player
                Debug.Log(
                    "Giving products client-side to the player for " +
                    "transaction " + transaction.EntityId
                );
                
                await action.Invoke();
                
                Debug.Log("Products have been given client-side.");
            }
            catch (Exception e)
            {
                // The action may have partially modified the inventory.
                transaction.State = SteamTransactionState.Exception;
                // prepare payload
                JsonObject exception = Serializer.ToJson(e);
                exception.Remove("$type");
                
                // upload the exception to the server
                await FacetClient.CallFacet(
                    (SteamPurchasingServerFacet f) => f.UploadClientException(
                        transaction.OrderId,
                        transaction.EntityId,
                        exception
                    )
                );
                
                // let the exception propagate upward
                throw;
            }
        }
    }
}