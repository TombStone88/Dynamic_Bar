using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Models;

namespace DynamicIsland.App.Services
{
    /// <summary>
    /// Coordinates discovery, incoming receiver server, and outgoing client for LocalSend.
    /// Acts as the single point of contact for UI controls and window state transitions.
    /// </summary>
    public class LocalSendTransferManager : IDisposable
    {
        private static readonly Lazy<LocalSendTransferManager> _instance = new(() => new LocalSendTransferManager());
        public static LocalSendTransferManager Instance => _instance.Value;

        public LocalSendDiscoveryService Discovery { get; }
        public LocalSendReceiverService Receiver { get; }
        public LocalSendClientService Client { get; }

        public TransferSession? CurrentSession { get; private set; }

        public event Action<TransferSession>? TransferStarted;
        public event Action<TransferSession>? TransferProgressChanged;
        public event Action<TransferSession>? TransferCompleted;
        public event Action<TransferSession>? TransferFailed;
        public event Action<TransferSession>? TransferCanceled;

        private bool _disposed;

        public LocalSendTransferManager()
        {
            Discovery = new LocalSendDiscoveryService();
            Receiver = new LocalSendReceiverService(Discovery);
            Client = new LocalSendClientService(Discovery.LocalDevice);

            Receiver.IncomingTransferRequested += OnReceiverIncomingTransferRequested;
            Receiver.TransferProgressUpdated += OnReceiverTransferProgressUpdated;
            Receiver.TransferCompleted += OnReceiverTransferCompleted;
            Receiver.TransferFailed += OnReceiverTransferFailed;
            Receiver.TransferCanceled += OnReceiverTransferCanceled;
        }

        public void Start()
        {
            Discovery.Start();
            Receiver.Start();
        }

        public void Stop()
        {
            Discovery.Stop();
            Receiver.Stop();
        }

        public async Task SendFilesAsync(DeviceDto target, IReadOnlyList<string> filePaths)
        {
            var session = new TransferSession
            {
                SessionId = Guid.NewGuid().ToString("N"),
                Direction = TransferDirection.Outgoing,
                Peer = target,
                Status = TransferStatus.WaitingForApproval,
                CancellationTokenSource = new CancellationTokenSource()
            };

            CurrentSession = session;
            Receiver.RegisterOutgoingSession(session);
            TransferStarted?.Invoke(session);

            try
            {
                await Client.SendFilesAsync(
                    target,
                    filePaths,
                    session,
                    s => TransferProgressChanged?.Invoke(s),
                    session.CancellationTokenSource.Token);

                TransferCompleted?.Invoke(session);
            }
            catch (OperationCanceledException)
            {
                session.Status = TransferStatus.Canceled;
                TransferCanceled?.Invoke(session);
            }
            catch (Exception ex)
            {
                session.Status = TransferStatus.Failed;
                session.ErrorMessage = ex.Message;
                TransferFailed?.Invoke(session);
            }
        }

        public void AcceptIncomingTransfer(TransferSession session)
        {
            if (session.ApprovalTcs != null && !session.ApprovalTcs.Task.IsCompleted)
            {
                session.ApprovalTcs.TrySetResult(true);
            }
        }

        public void RejectIncomingTransfer(TransferSession session)
        {
            if (session.ApprovalTcs != null && !session.ApprovalTcs.Task.IsCompleted)
            {
                session.ApprovalTcs.TrySetResult(false);
            }
            session.Status = TransferStatus.Rejected;
            TransferCanceled?.Invoke(session);
        }

        public void CancelActiveTransfer()
        {
            if (CurrentSession == null) return;

            CurrentSession.Status = TransferStatus.Canceled;
            CurrentSession.CancellationTokenSource?.Cancel();

            if (CurrentSession.Direction == TransferDirection.Outgoing && CurrentSession.Peer != null)
            {
                _ = Task.Run(() => Client.CancelAsync(CurrentSession.Peer, CurrentSession.SessionId));
            }
            else if (CurrentSession.Direction == TransferDirection.Incoming)
            {
                Receiver.CancelSession(CurrentSession.SessionId);
            }

            TransferCanceled?.Invoke(CurrentSession);
        }

        private void OnReceiverIncomingTransferRequested(TransferSession session)
        {
            CurrentSession = session;
            TransferStarted?.Invoke(session);
        }

        private void OnReceiverTransferProgressUpdated(TransferSession session)
        {
            if (CurrentSession?.SessionId == session.SessionId)
            {
                TransferProgressChanged?.Invoke(session);
            }
        }

        private void OnReceiverTransferCompleted(TransferSession session)
        {
            if (CurrentSession?.SessionId == session.SessionId)
            {
                TransferCompleted?.Invoke(session);
            }
        }

        private void OnReceiverTransferFailed(TransferSession session)
        {
            if (CurrentSession?.SessionId == session.SessionId)
            {
                TransferFailed?.Invoke(session);
            }
        }

        private void OnReceiverTransferCanceled(TransferSession session)
        {
            if (CurrentSession?.SessionId == session.SessionId)
            {
                TransferCanceled?.Invoke(session);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Stop();
            Discovery.Dispose();
            Receiver.Dispose();
            Client.Dispose();
        }
    }
}
