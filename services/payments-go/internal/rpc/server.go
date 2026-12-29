// Package rpc реализует внутренний интерфейс чтения платежей.
package rpc

import (
	"context"
	"errors"
	"strings"
	"time"

	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/payment"
	"github.com/Alex725-2/OrderFlow/services/payments-go/internal/rpc/paymentspb"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/types/known/timestamppb"
)

const historyLimit = 50

type Reader interface {
	Get(context.Context, string) (payment.Snapshot, error)
}

type Server struct {
	paymentspb.UnimplementedPaymentServiceServer
	store Reader
}

func New(store Reader) *Server {
	return &Server{store: store}
}

func (s *Server) GetPaymentStatus(ctx context.Context, req *paymentspb.GetPaymentStatusRequest) (*paymentspb.GetPaymentStatusResponse, error) {
	id := strings.ToLower(req.GetPaymentId())
	if !payment.ValidID(id) {
		return nil, status.Error(codes.InvalidArgument, "invalid payment ID")
	}

	ctx, cancel := context.WithTimeout(ctx, 3*time.Second)
	defer cancel()
	snapshot, err := s.store.Get(ctx, id)
	if ctx.Err() != nil {
		return nil, status.FromContextError(ctx.Err()).Err()
	}
	if err != nil {
		switch {
		case errors.Is(err, payment.ErrNotFound):
			return nil, status.Error(codes.NotFound, "payment not found")
		case errors.Is(err, context.DeadlineExceeded), errors.Is(err, context.Canceled):
			return nil, status.FromContextError(err).Err()
		default:
			return nil, status.Error(codes.Unavailable, "payment status unavailable")
		}
	}
	res := &paymentspb.GetPaymentStatusResponse{
		PaymentId: snapshot.PaymentID, OrderId: snapshot.OrderID, State: state(snapshot.State),
		Version: int32(snapshot.Version), Attempts: int32(snapshot.Attempts), Reason: snapshot.Reason,
		UpdatedAt: timestamppb.New(snapshot.UpdatedAt), Compensation: snapshot.Compensation,
	}
	events := snapshot.Events
	if len(events) > historyLimit {
		events = events[len(events)-historyLimit:]
	}
	for _, e := range events {
		res.History = append(res.History, &paymentspb.PaymentHistoryEntry{
			Version: int32(e.Version), Kind: string(e.Kind), Attempts: int32(e.Attempts),
			Reason: e.Reason, Outcome: e.Outcome, OccurredAt: timestamppb.New(e.OccurredAt),
		})
	}
	return res, nil
}

func state(s payment.State) paymentspb.PaymentState {
	switch s {
	case payment.Pending:
		return paymentspb.PaymentState_PAYMENT_STATE_PENDING
	case payment.RetryScheduled:
		return paymentspb.PaymentState_PAYMENT_STATE_RETRY_SCHEDULED
	case payment.Succeeded:
		return paymentspb.PaymentState_PAYMENT_STATE_SUCCEEDED
	case payment.Declined:
		return paymentspb.PaymentState_PAYMENT_STATE_DECLINED
	case payment.RetryExhausted:
		return paymentspb.PaymentState_PAYMENT_STATE_RETRY_EXHAUSTED
	case payment.Voided:
		return paymentspb.PaymentState_PAYMENT_STATE_VOIDED
	case payment.Reversed:
		return paymentspb.PaymentState_PAYMENT_STATE_REVERSED
	default:
		return paymentspb.PaymentState_PAYMENT_STATE_UNSPECIFIED
	}
}
