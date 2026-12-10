import { registerMessages, t } from '../app/locale';
import type { NotificationTestResult } from './notification-commands';

registerMessages({
  通知任务: 'Notifications',
  '管理 SMTP 和 Webhook 渠道、排序与发送测试': 'Manage SMTP and webhook channels, order, and delivery tests',
  '？': '?',
  'SMTP 邮件': 'SMTP email',
  '飞书 Webhook': 'Feishu webhook',
  '企业微信 Webhook': 'WeCom webhook',
  'Slack Webhook': 'Slack webhook',
  'Discord Webhook': 'Discord webhook',
  '通用 Webhook': 'Generic webhook',
  任务上限: 'Task limit',
  保存上限: 'Save limit',
  '通知任务加载中…': 'Loading notifications…',
  已启用: 'Enabled',
  已停用: 'Disabled',
  测试: 'Test',
  尚未添加通知任务: 'No notification tasks added yet',
  '点击右上角“添加通知任务”，配置 SMTP 或 Webhook 发送目标。':
    'Click “Add notification” at the top right to configure an SMTP or webhook destination.',
  删除通知任务: 'Delete notification',
  '删除「{name}」会清除其发送凭据。引用它的配置将无法再通过该任务发送通知。':
    'Deleting “{name}” clears its delivery credentials. Configurations that reference it will stop sending through it.',
  编辑通知任务: 'Edit notification',
  添加通知任务: 'Add notification task',
  '渠道：': 'Channel: ',
  凭据: 'Credentials',
  已配置: 'Configured',
  未配置: 'Not configured',
  不可读取: 'Cannot be read',
  保留: 'Keep',
  清除: 'Clear',
  设为新值: 'Set new value',
  新值: 'New value',
  测试已保存任务: 'Test saved notification',
  通知任务加载失败: 'Failed to load notifications',
  '测试已送入队列。': 'Test queued.',
  '通知任务已更新。': 'Notification updated.',
  操作失败: 'Operation failed',
  '任务上限须为 1–99。': 'Task limit must be between 1 and 99.',
  凭据状态读取失败: 'Failed to read credential status',
  缺少新值: 'New value is required',
  '保存失败；草稿已保留': 'Save failed; draft preserved',
  '先保存当前修改，再测试已保存的任务。': 'Save your changes before testing the saved notification.',
  '测试通知已送达。': 'Test notification delivered.',
  '离线模拟投递成功。': 'The offline delivery simulation succeeded.',
  '离线模拟投递失败样例。': 'The offline delivery simulation returned the sample failure.',
  '已跳过测试通知发送。请检查通知任务是否启用。': 'Test notification skipped. Check whether the notification task is enabled.',
  '未能确认送达。请检查连接和接收端记录，再决定是否重试。':
    'Delivery could not be confirmed. Check the connection and recipient logs before retrying.',
  'Webhook 返回 HTTP {status}，请检查接收服务的状态。': 'The webhook returned HTTP {status}. Check the receiving service.',
  'Webhook 发送失败。请检查通知地址和接收服务的状态。': 'Webhook delivery failed. Check the notification URL and receiving service.',
  'SMTP 返回状态码 {status}，请检查服务器、账号和收件人。': 'SMTP returned status {status}. Check the server, account, and recipients.',
  'SMTP 发送失败。请检查服务器、账号和收件人。': 'SMTP delivery failed. Check the server, account, and recipients.',
  测试请求失败: 'Test request failed',
  编辑通知: 'Edit notification',
  任务名称: 'Task name',
  启用此任务: 'Enable this task',
  '启用后，选择此任务的用户、队列或扩展任务可发送通知；禁用时跳过发送。':
    'Users, queues and extension tasks can send through this task when enabled; delivery is skipped when disabled.',
  发送截图: 'Attach screenshots',
  '脚本完成通知附带所选截图；队列汇总通知不附图':
    'Attach selected screenshots to script completion notices; queue summaries have no images.',
  'SMTP 服务器': 'SMTP server',
  端口: 'Port',
  加密方式: 'Security',
  账号: 'Account',
  授权码: 'Password',
  '收件人（逗号分隔）': 'Recipients (comma separated)',
  '发件人显示地址（留空=账号）': 'From address (blank uses account)',
  主题前缀: 'Subject prefix',
  超时秒数: 'Timeout (seconds)',
  'Webhook 类型': 'Webhook type',
  'Webhook 签名密钥': 'Webhook signing secret',
  'generic 自定义模板（JSON）': 'Generic custom template (JSON)',
  留空不修改: 'Leave blank to keep',
  测试通知: 'Test notification',
  拖拽排序: 'Drag to reorder',
  '通知任务已删除，当前草稿已保留。': 'The notification was deleted; your draft is preserved.',
  '无法读取最新通知任务，草稿已保留。': 'Could not read the latest notification; your draft is preserved.'
});

export function notificationTestMessage(result: NotificationTestResult, kind: 'smtp' | 'webhook'): string {
  if (result.isSimulated) return t(result.state === 'succeeded' ? '离线模拟投递成功。' : '离线模拟投递失败样例。');
  if (result.state === 'succeeded') return t('测试通知已送达。');
  if (result.state === 'skipped') return t('已跳过测试通知发送。请检查通知任务是否启用。');
  if (result.state === 'unknown') return t('未能确认送达。请检查连接和接收端记录，再决定是否重试。');
  const status = result.protocolStatusCode;
  if (kind === 'smtp') return status === null ? t('SMTP 发送失败。请检查服务器、账号和收件人。') :
    t('SMTP 返回状态码 {status}，请检查服务器、账号和收件人。').replace('{status}', String(status));
  return status === null ? t('Webhook 发送失败。请检查通知地址和接收服务的状态。') :
    t('Webhook 返回 HTTP {status}，请检查接收服务的状态。').replace('{status}', String(status));
}
