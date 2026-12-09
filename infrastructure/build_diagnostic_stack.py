"""Generate the CloudFormation template for the private diagnostics sink."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parent
GROUP = "/wechat-customer-assistant/remote-diagnostics"
code = (ROOT / "diagnostic_lambda.py").read_text(encoding="utf-8")
template = {
    "AWSTemplateFormatVersion": "2010-09-09",
    "Description": "Authenticated diagnostic logs for the WeChat assistant",
    "Resources": {
        "Devices": {"Type": "AWS::DynamoDB::Table", "Properties": {
            "BillingMode": "PAY_PER_REQUEST", "AttributeDefinitions": [{"AttributeName": "device", "AttributeType": "S"}],
            "KeySchema": [{"AttributeName": "device", "KeyType": "HASH"}],
            "PointInTimeRecoverySpecification": {"PointInTimeRecoveryEnabled": False},
        }},
        "Diagnostics": {"Type": "AWS::Logs::LogGroup", "Properties": {"LogGroupName": GROUP, "RetentionInDays": 30}},
        "Role": {"Type": "AWS::IAM::Role", "Properties": {
            "AssumeRolePolicyDocument": {"Version": "2012-10-17", "Statement": [{
                "Effect": "Allow", "Principal": {"Service": "lambda.amazonaws.com"}, "Action": "sts:AssumeRole"}]},
            "Policies": [{"PolicyName": "diagnostic-device-lookup-and-write", "PolicyDocument": {
                "Version": "2012-10-17", "Statement": [
                    {"Effect": "Allow", "Action": ["dynamodb:GetItem"], "Resource": {"Fn::GetAtt": ["Devices", "Arn"]}},
                    {"Effect": "Allow", "Action": ["logs:CreateLogStream", "logs:PutLogEvents"], "Resource": [
                        {"Fn::Sub": "arn:${AWS::Partition}:logs:${AWS::Region}:${AWS::AccountId}:log-group:/wechat-customer-assistant/remote-diagnostics:*"},
                        {"Fn::Sub": "arn:${AWS::Partition}:logs:${AWS::Region}:${AWS::AccountId}:log-group:/aws/lambda/wechat-assistant-diagnostics-ingest:*"}]},
                ]}}],
        }},
        "Ingest": {"Type": "AWS::Lambda::Function", "Properties": {
            "FunctionName": "wechat-assistant-diagnostics-ingest",
            "Runtime": "python3.13", "Handler": "index.handler", "Role": {"Fn::GetAtt": ["Role", "Arn"]},
            "Timeout": 10, "MemorySize": 128, "ReservedConcurrentExecutions": 2,
            "Code": {"ZipFile": code},
            "Environment": {"Variables": {"DEVICE_TABLE": {"Ref": "Devices"}, "LOG_GROUP": {"Ref": "Diagnostics"}}},
        }},
        "Url": {"Type": "AWS::Lambda::Url", "Properties": {"AuthType": "NONE", "TargetFunctionArn": {"Fn::GetAtt": ["Ingest", "Arn"]}}},
        "UrlPermission": {"Type": "AWS::Lambda::Permission", "Properties": {
            "Action": "lambda:InvokeFunctionUrl", "FunctionName": {"Ref": "Ingest"}, "Principal": "*", "FunctionUrlAuthType": "NONE"}},
        "InvocationPermission": {"Type": "AWS::Lambda::Permission", "Properties": {
            "Action": "lambda:InvokeFunction", "FunctionName": {"Ref": "Ingest"}, "Principal": "*", "InvokedViaFunctionUrl": True}},
        "LambdaLogs": {"Type": "AWS::Logs::LogGroup", "Properties": {
            "LogGroupName": {"Fn::Sub": "/aws/lambda/${Ingest}"}, "RetentionInDays": 14}},
    },
    "Outputs": {
        "Endpoint": {"Value": {"Fn::GetAtt": ["Url", "FunctionUrl"]}},
        "DeviceTable": {"Value": {"Ref": "Devices"}},
        "LogGroup": {"Value": {"Ref": "Diagnostics"}},
        "FunctionName": {"Value": {"Ref": "Ingest"}},
    },
}
output = ROOT.parent / ".run" / "cloud-diagnostics-stack.json"
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(template, ensure_ascii=False), encoding="utf-8")
print(output)
