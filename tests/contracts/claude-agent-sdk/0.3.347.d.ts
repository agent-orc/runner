// Excerpts from @anthropic-ai/claude-agent-sdk@0.3.347, sdk.d.ts.
// Unused fields, declaration comments and control request variants are omitted.
// https://registry.npmjs.org/@anthropic-ai/claude-agent-sdk/-/claude-agent-sdk-0.3.347.tgz

import type { MessageParam } from '@anthropic-ai/sdk/resources';
import type { UUID } from 'crypto';

export declare type SDKUserMessage = {
    type: 'user';
    message: MessageParam;
    parent_tool_use_id: string | null;
    priority?: 'now' | 'next' | 'later';
    origin?: SDKMessageOrigin;
    uuid?: UUID;
    session_id?: string;
};

export declare type SDKMessageOrigin = {
    kind: 'human';
};

export declare type SDKResultSuccess = {
    type: 'result';
    subtype: 'success';
    is_error: boolean;
    user_message_uuid?: string;
    user_message_uuids?: string[];
    queued_turn_count?: number;
};

export declare type SDKResultError = {
    type: 'result';
    subtype: 'error_during_execution' | 'error_max_turns' | 'error_max_budget_usd' | 'error_max_structured_output_retries';
    is_error: boolean;
    user_message_uuid?: string;
    user_message_uuids?: string[];
    queued_turn_count?: number;
};

export declare type SDKSystemMessage = {
    type: 'system';
    subtype: 'init';
    session_id: string;
    capabilities?: string[];
};

export declare type SDKControlRequest = {
    type: 'control_request';
    request_id: string;
    request: SDKControlRequestInner;
};
declare type SDKControlRequestInner = SDKControlInterruptRequest;
declare type SDKControlInterruptRequest = {
    subtype: 'interrupt';
    cancel_queued?: boolean;
};

export declare type SDKControlResponse = {
    type: 'control_response';
    response: ControlResponse | ControlErrorResponse;
};
declare type ControlResponse = {
    subtype: 'success';
    request_id: string;
    response?: Record<string, unknown>;
};
declare type ControlErrorResponse = {
    subtype: 'error';
    request_id: string;
    error: string;
};

export declare type SDKControlInterruptResponse = {
    still_queued: string[];
    cancelled?: string[];
};
